// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using Godot;
using Godot.Collections;

namespace osu.Framework.Godot.Graphics.Pipelines
{
    internal readonly record struct UniformSetCacheKey(
        Rid ShaderRid,
        uint SetIndex,
        RenderingDevice.UniformType PrimaryType,
        int Binding0,
        Rid Rid0,
        int Binding1,
        Rid Rid1);

    /// <summary>
    /// Persistent <see cref="RenderingDevice.UniformSetCreate"/> cache with reverse resource dependency tracking,
    /// freeing dependent descriptor sets immediately whenever a texture, sampler, buffer, or shader RID is disposed.
    /// </summary>
    internal sealed class GodotUniformSetCache : IDisposable
    {
        private readonly RenderingDevice rd;

        private readonly System.Collections.Generic.Dictionary<UniformSetCacheKey, Rid> setCache =
            new System.Collections.Generic.Dictionary<UniformSetCacheKey, Rid>();

        private readonly System.Collections.Generic.Dictionary<Rid, HashSet<UniformSetCacheKey>> reverseIndex =
            new System.Collections.Generic.Dictionary<Rid, HashSet<UniformSetCacheKey>>();

        public int Count => setCache.Count;

        public GodotUniformSetCache(RenderingDevice rd)
        {
            this.rd = rd;
        }

        public Rid GetOrCreateBufferSet(Rid shaderRid, uint setIndex, int binding, Rid bufferRid, bool isStorageBuffer)
        {
            var type = isStorageBuffer ? RenderingDevice.UniformType.StorageBuffer : RenderingDevice.UniformType.UniformBuffer;
            var key = new UniformSetCacheKey(shaderRid, setIndex, type, binding, bufferRid, -1, default);

            if (setCache.TryGetValue(key, out Rid cached) && cached.IsValid && rd.UniformSetIsValid(cached))
                return cached;

            var u0 = new RDUniform
            {
                UniformType = type,
                Binding = binding
            };
            u0.AddId(bufferRid);

            var uniforms = new Array<RDUniform> { u0 };
            Rid setRid = rd.UniformSetCreate(uniforms, shaderRid, setIndex);
            if (!setRid.IsValid)
                throw new InvalidOperationException($"UniformSetCreate failed for buffer set {setIndex} on shader {shaderRid.Id}.");

            registerSet(key, setRid);
            return setRid;
        }

        public Rid GetOrCreateTextureSamplerSet(Rid shaderRid, uint setIndex, int texBinding, Rid textureRid, int sampBinding, Rid samplerRid)
        {
            var key = new UniformSetCacheKey(shaderRid, setIndex, RenderingDevice.UniformType.Texture, texBinding, textureRid, sampBinding, samplerRid);

            if (setCache.TryGetValue(key, out Rid cached) && cached.IsValid && rd.UniformSetIsValid(cached))
                return cached;

            var uTex = new RDUniform
            {
                UniformType = RenderingDevice.UniformType.Texture,
                Binding = texBinding
            };
            uTex.AddId(textureRid);

            var uSamp = new RDUniform
            {
                UniformType = RenderingDevice.UniformType.Sampler,
                Binding = sampBinding
            };
            uSamp.AddId(samplerRid);

            var uniforms = new Array<RDUniform> { uTex, uSamp };
            Rid setRid = rd.UniformSetCreate(uniforms, shaderRid, setIndex);
            if (!setRid.IsValid)
                throw new InvalidOperationException($"UniformSetCreate failed for texture/sampler set {setIndex} on shader {shaderRid.Id}.");

            registerSet(key, setRid);
            return setRid;
        }

        public void InvalidateResource(Rid resourceRid)
        {
            if (!resourceRid.IsValid || !reverseIndex.TryGetValue(resourceRid, out var keys))
                return;

            // Snapshot keys because removeKey mutates reverseIndex sets.
            var snapshot = new List<UniformSetCacheKey>(keys);
            foreach (var key in snapshot)
            {
                if (setCache.Remove(key, out Rid setRid))
                {
                    if (setRid.IsValid && rd.UniformSetIsValid(setRid))
                        rd.FreeRid(setRid);
                }

                unlinkReverse(key.ShaderRid, key);
                unlinkReverse(key.Rid0, key);
                if (key.Rid1.IsValid)
                    unlinkReverse(key.Rid1, key);
            }

            reverseIndex.Remove(resourceRid);
        }

        private void registerSet(in UniformSetCacheKey key, Rid setRid)
        {
            setCache[key] = setRid;
            linkReverse(key.ShaderRid, key);
            linkReverse(key.Rid0, key);
            if (key.Rid1.IsValid)
                linkReverse(key.Rid1, key);
        }

        private void linkReverse(Rid rid, in UniformSetCacheKey key)
        {
            if (!rid.IsValid)
                return;

            if (!reverseIndex.TryGetValue(rid, out var set))
            {
                set = new HashSet<UniformSetCacheKey>();
                reverseIndex[rid] = set;
            }

            set.Add(key);
        }

        private void unlinkReverse(Rid rid, in UniformSetCacheKey key)
        {
            if (rid.IsValid && reverseIndex.TryGetValue(rid, out var set))
            {
                set.Remove(key);
                if (set.Count == 0)
                    reverseIndex.Remove(rid);
            }
        }

        public void Dispose()
        {
            foreach (var (_, setRid) in setCache)
            {
                if (setRid.IsValid && rd.UniformSetIsValid(setRid))
                    rd.FreeRid(setRid);
            }

            setCache.Clear();
            reverseIndex.Clear();
        }
    }
}
