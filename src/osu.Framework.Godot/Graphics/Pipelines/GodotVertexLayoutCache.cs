// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Godot;
using Godot.Collections;
using osu.Framework.Graphics.Rendering.Vertices;
using osuTK.Graphics.ES30;

namespace osu.Framework.Godot.Graphics.Pipelines
{
    internal readonly record struct VertexAttributeSpec(uint Location, uint Offset, RenderingDevice.DataFormat Format);

    internal sealed class ReflectedVertexLayout
    {
        public readonly uint Stride;
        public readonly VertexAttributeSpec[] Attributes;

        public ReflectedVertexLayout(uint stride, VertexAttributeSpec[] attributes)
        {
            Stride = stride;
            Attributes = attributes;
        }
    }

    /// <summary>
    /// Reflects <c>osu!framework</c> <see cref="IVertex"/> structs (<see cref="VertexMemberAttribute"/>) into Godot
    /// <see cref="RenderingDevice.VertexFormatCreate"/> IDs using explicit interleaved <c>Binding = 0</c>.
    /// </summary>
    internal sealed class GodotVertexLayoutCache
    {
        private static readonly System.Collections.Generic.Dictionary<Type, ReflectedVertexLayout> reflected_types =
            new System.Collections.Generic.Dictionary<Type, ReflectedVertexLayout>();

        private readonly System.Collections.Generic.Dictionary<(Type Type, ulong InputMask), long> formatCache =
            new System.Collections.Generic.Dictionary<(Type Type, ulong InputMask), long>();

        public static ReflectedVertexLayout GetReflectedLayout<TVertex>()
            where TVertex : unmanaged, IVertex
            => GetReflectedLayout(typeof(TVertex), (uint)Marshal.SizeOf<TVertex>());

        public static ReflectedVertexLayout GetReflectedLayout(Type vertexType, uint stride)
        {
            lock (reflected_types)
            {
                if (reflected_types.TryGetValue(vertexType, out var existing))
                    return existing;

                var specs = new List<VertexAttributeSpec>();
                uint nextLocation = 0;
                collectAttributesRecursive(vertexType, 0, ref nextLocation, specs);

                var layout = new ReflectedVertexLayout(stride, specs.ToArray());
                reflected_types[vertexType] = layout;
                return layout;
            }
        }

        public long GetOrCreateVertexFormat(RenderingDevice rd, Type vertexType, uint stride, ulong shaderVertexInputMask)
        {
            // Key strictly by vertexType (do NOT prune attributes by Godot's ShaderGetVertexInputAttributeMask,
            // because SPIR-V RelaxedPrecision inputs such as `lowp vec4 m_Colour` and `mediump vec2 m_BlendRange`
            // can be omitted from Godot's reflected input mask while still consumed by the compiled shader!).
            var key = (vertexType, 0UL);
            if (formatCache.TryGetValue(key, out long cachedFormatId))
                return cachedFormatId;

            ReflectedVertexLayout layout = GetReflectedLayout(vertexType, stride);
            var gdAttrs = new Array<RDVertexAttribute>();

            foreach (var spec in layout.Attributes)
            {
                gdAttrs.Add(new RDVertexAttribute
                {
                    Binding = 0,
                    Location = spec.Location,
                    Offset = spec.Offset,
                    Stride = layout.Stride,
                    Format = spec.Format,
                    Frequency = RenderingDevice.VertexFrequency.Vertex
                });
            }

            long formatId = gdAttrs.Count > 0 ? rd.VertexFormatCreate(gdAttrs) : -1;
            formatCache[key] = formatId;
            return formatId;
        }

        public void Clear() => formatCache.Clear();

        private static void collectAttributesRecursive(Type type, int baseOffset, ref uint locationCounter, List<VertexAttributeSpec> output)
        {
            foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                int fieldOffset = baseOffset + Marshal.OffsetOf(type, field.Name).ToInt32();

                if (typeof(IVertex).IsAssignableFrom(field.FieldType))
                {
                    collectAttributesRecursive(field.FieldType, fieldOffset, ref locationCounter, output);
                }
                else if (field.GetCustomAttribute<VertexMemberAttribute>(true) is VertexMemberAttribute attrib)
                {
                    output.Add(new VertexAttributeSpec(
                        locationCounter++,
                        (uint)fieldOffset,
                        mapVertexFormat(attrib.Type, attrib.Count, attrib.Normalized)));
                }
            }
        }

        private static RenderingDevice.DataFormat mapVertexFormat(VertexAttribPointerType type, int count, bool normalized)
        {
            switch (type)
            {
                case VertexAttribPointerType.Float:
                    return count switch
                    {
                        1 => RenderingDevice.DataFormat.R32Sfloat,
                        2 => RenderingDevice.DataFormat.R32G32Sfloat,
                        3 => RenderingDevice.DataFormat.R32G32B32Sfloat,
                        4 => RenderingDevice.DataFormat.R32G32B32A32Sfloat,
                        _ => throw new ArgumentOutOfRangeException(nameof(count), $"Unsupported float vertex component count {count}.")
                    };

                case VertexAttribPointerType.UnsignedByte:
                    if (count == 4)
                        return normalized ? RenderingDevice.DataFormat.R8G8B8A8Unorm : RenderingDevice.DataFormat.R8G8B8A8Uint;
                    if (count == 2)
                        return normalized ? RenderingDevice.DataFormat.R8G8Unorm : RenderingDevice.DataFormat.R8G8Uint;
                    if (count == 1)
                        return normalized ? RenderingDevice.DataFormat.R8Unorm : RenderingDevice.DataFormat.R8Uint;
                    break;

                case VertexAttribPointerType.Byte:
                    if (count == 4)
                        return normalized ? RenderingDevice.DataFormat.R8G8B8A8Snorm : RenderingDevice.DataFormat.R8G8B8A8Sint;
                    break;

                case VertexAttribPointerType.Short:
                    if (count == 2)
                        return normalized ? RenderingDevice.DataFormat.R16G16Snorm : RenderingDevice.DataFormat.R16G16Sint;
                    if (count == 4)
                        return normalized ? RenderingDevice.DataFormat.R16G16B16A16Snorm : RenderingDevice.DataFormat.R16G16B16A16Sint;
                    break;

                case VertexAttribPointerType.UnsignedShort:
                    if (count == 2)
                        return normalized ? RenderingDevice.DataFormat.R16G16Unorm : RenderingDevice.DataFormat.R16G16Uint;
                    if (count == 4)
                        return normalized ? RenderingDevice.DataFormat.R16G16B16A16Unorm : RenderingDevice.DataFormat.R16G16B16A16Uint;
                    break;

                case VertexAttribPointerType.Int:
                    return count switch
                    {
                        1 => RenderingDevice.DataFormat.R32Sint,
                        2 => RenderingDevice.DataFormat.R32G32Sint,
                        3 => RenderingDevice.DataFormat.R32G32B32Sint,
                        4 => RenderingDevice.DataFormat.R32G32B32A32Sint,
                        _ => throw new ArgumentOutOfRangeException(nameof(count))
                    };
            }

            throw new NotSupportedException($"Unsupported vertex attribute ({type}, count={count}, normalized={normalized}).");
        }
    }
}
