// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;

namespace osu.Framework.Godot.Graphics.Shaders
{
    internal sealed class GodotShaderPart : IShaderPart
    {
        private static readonly Regex include_pattern = new Regex(@"^\s*#\s*include\s+[""<](.*)["">]");

        private static readonly Regex set_declaration_pattern = new Regex(
            @"^(\s*layout\s*\([^)]*?\bset\s*=\s*)(-?\d+)([^)]*\)\s*(?:(?:readonly\s+|writeonly\s+)?buffer|uniform)\b.*)$",
            RegexOptions.Multiline | RegexOptions.Compiled);

        private static readonly Regex texture_or_sampler_pattern = new Regex(
            @"\buniform\s+(?:(?:lowp|mediump|highp)\s+)?(?:u?sampler\w*|i?texture\w*|sampler)\b",
            RegexOptions.Compiled);

        public readonly ShaderPartType Type;

        private readonly IShaderStore store;
        private string header = string.Empty;
        private readonly string bodyCode;

        public GodotShaderPart(IShaderStore store, byte[]? data, ShaderPartType type, bool useStructuredBuffers = true)
        {
            this.store = store;
            Type = type;

            string prefix = useStructuredBuffers ? string.Empty : "#define OSU_GRAPHICS_NO_SSBO\n";
            bodyCode = prefix + loadFile(data, mainFile: true);
        }

        public string Header => header;

        public string BodyCode => bodyCode;

        private string loadFile(byte[]? bytes, bool mainFile)
        {
            if (bytes == null)
                return string.Empty;

            var builder = new StringBuilder();

            if (mainFile)
            {
                builder.AppendLine(loadFile(store.GetRawData("Internal/sh_Compatibility.h"), mainFile: false));
                builder.AppendLine(loadFile(store.GetRawData("Internal/sh_GlobalUniforms.h"), mainFile: false));
            }

            using (var ms = new MemoryStream(bytes))
            using (var sr = new StreamReader(ms))
            {
                while (sr.Peek() != -1)
                {
                    string? line = sr.ReadLine();

                    if (string.IsNullOrEmpty(line))
                    {
                        builder.AppendLine(line);
                        continue;
                    }

                    string trimmed = line.TrimStart();

                    if (trimmed.StartsWith("#version", StringComparison.Ordinal))
                    {
                        header = trimmed + '\n' + header;
                        continue;
                    }

                    if (trimmed.StartsWith("#extension", StringComparison.Ordinal))
                    {
                        header += trimmed + '\n';
                        continue;
                    }

                    Match includeMatch = include_pattern.Match(line);
                    if (includeMatch.Success)
                    {
                        string includeName = includeMatch.Groups[1].Value.Trim();
                        builder.AppendLine(loadFile(store.GetRawData(includeName), mainFile: false));
                    }
                    else
                    {
                        builder.AppendLine(line);
                    }
                }
            }

            string output = builder.ToString();
            if (!mainFile)
                return output;

            string outputWrapper = loadFile(store.GetRawData($"Internal/sh_{Type}_Output.h"), mainFile: false);
            if (!string.IsNullOrEmpty(outputWrapper))
            {
                const string real_main_name = "__internal_real_main";

                // IMPORTANT for Godot RenderingDevice:
                // Never inject Veldrid's D3D11 WithPassthroughInput dummy fragment color attachments (locations 1..N),
                // because RenderingDevice validates shader->fragment_output_mask against framebuffer color attachment count (0x1).
                outputWrapper = outputWrapper
                                .Replace("{{ real_main }}", real_main_name)
                                .Replace("{{ fragment_output_layout }}", string.Empty)
                                .Replace("{{ fragment_output_assignment }}", string.Empty);

                output = Regex.Replace(output, @"void\s+main\s*\([^)]*\)", $"void {real_main_name}()") + '\n' + outputWrapper + '\n';
            }

            return output;
        }

        /// <summary>
        /// Normalizes <c>layout(..., set = K, ...)</c> across the paired Vertex and Fragment shaders simultaneously:
        /// 1. Resolves any non-negative cross-stage set collision (e.g. <c>sh_Particle.vs</c> UBO at <c>set = 0</c> vs <c>sh_Texture.fs</c> texture/sampler at <c>set = 0</c>).
        /// 2. Shifts all sets by <c>|minSet|</c> so negative internal sets (such as <c>g_GlobalUniforms</c> at <c>set = -1</c>) start cleanly at <c>set = 0</c>.
        /// </summary>
        public static (string VertexGlsl, string FragmentGlsl) BuildNormalizedGlslPair(GodotShaderPart vertex, GodotShaderPart fragment)
        {
            string vsBody = vertex.BodyCode;
            string fsBody = fragment.BodyCode;

            var vsMatches = set_declaration_pattern.Matches(vsBody).Cast<Match>().ToList();
            var fsMatches = set_declaration_pattern.Matches(fsBody).Cast<Match>().ToList();

            var fsNonNegSets = new Dictionary<int, bool>(); // set -> isTextureOrSampler
            foreach (Match m in fsMatches)
            {
                int s = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                if (s >= 0)
                {
                    bool isTex = texture_or_sampler_pattern.IsMatch(m.Value);
                    fsNonNegSets[s] = fsNonNegSets.TryGetValue(s, out bool prev) ? (prev || isTex) : isTex;
                }
            }

            bool hasVsCollision = false;
            foreach (Match m in vsMatches)
            {
                int s = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                if (s >= 0 && fsNonNegSets.ContainsKey(s))
                {
                    // Collision: both VS and FS declare non-shared resources at the same non-negative set (e.g. sh_Particle.vs + sh_Texture.fs).
                    hasVsCollision = true;
                    break;
                }
            }

            if (hasVsCollision && fsNonNegSets.Count > 0)
            {
                int bumpOffset = fsNonNegSets.Keys.Max() + 1;
                vsBody = set_declaration_pattern.Replace(vsBody, match =>
                {
                    int s = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    if (s >= 0)
                        s += bumpOffset;

                    return $"{match.Groups[1].Value}{s}{match.Groups[3].Value}";
                });

                vsMatches = set_declaration_pattern.Matches(vsBody).Cast<Match>().ToList();
            }

            int minSet = 0;
            foreach (Match m in vsMatches)
                minSet = Math.Min(minSet, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
            foreach (Match m in fsMatches)
                minSet = Math.Min(minSet, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));

            int shift = Math.Abs(minSet);
            if (shift > 0)
            {
                vsBody = shiftSets(vsBody, shift);
                fsBody = shiftSets(fsBody, shift);
            }

            return (vertex.Header + '\n' + vsBody, fragment.Header + '\n' + fsBody);
        }

        private static string shiftSets(string code, int shift)
        {
            return set_declaration_pattern.Replace(code, match =>
            {
                int s = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) + shift;
                return $"{match.Groups[1].Value}{s}{match.Groups[3].Value}";
            });
        }

        public void Dispose()
        {
        }
    }
}
