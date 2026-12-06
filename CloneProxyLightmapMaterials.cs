using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Lightmap restore for MultiSheet <see cref="Graphics.DrawMesh"/> clone proxies.
    ///
    /// Rink-1 combined meshes are lightmapped. Clones draw the same UV2/atlas slices at an
    /// offset, but without pushing <c>unity_Lightmap</c> / ST into a property block the
    /// URP Lit shader (LIGHTMAP_ON) samples garbage — soft, muddy ice on rinks 2–6.
    /// Mirrors CompTweaksUnlimited <c>ArenaProxyLightmapMaterials</c> for the MultiSheet path.
    /// </summary>
    internal static class CloneProxyLightmapMaterials
    {
        private static readonly Dictionary<long, Material> LightmappedMaterials = new Dictionary<long, Material>();
        private static readonly Dictionary<int, Material> AmbientOnlyMaterials = new Dictionary<int, Material>();
        private static readonly Dictionary<Texture, MipPin> PinnedMips = new Dictionary<Texture, MipPin>();
        private static readonly int LightmapHdrId = Shader.PropertyToID("unity_Lightmap_HDR");
        private static readonly string[] MaterialTextureProps =
        {
            "_BaseMap", "_MainTex", "_BumpMap", "_MetallicGlossMap",
            "_OcclusionMap", "_EmissionMap", "_SpecGlossMap", "_DetailAlbedoMap"
        };
        private static readonly PropertyInfo RequestedMipProp =
            typeof(Texture).GetProperty("requestedMipmapLevel",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly PropertyInfo StreamingActiveProp =
            typeof(QualitySettings).GetProperty("streamingMipmapsActive",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        private static bool streamingWasActive;
        private static bool streamingOverridden;
        private static bool loggedPin;

        private struct MipPin
        {
            public object Requested;
            public int Aniso;
        }

        internal static void Clear()
        {
            UnpinStreamingMips();

            foreach (KeyValuePair<long, Material> pair in LightmappedMaterials)
            {
                if (pair.Value != null)
                    Object.Destroy(pair.Value);
            }
            LightmappedMaterials.Clear();

            foreach (KeyValuePair<int, Material> pair in AmbientOnlyMaterials)
            {
                if (pair.Value != null)
                    Object.Destroy(pair.Value);
            }
            AmbientOnlyMaterials.Clear();
        }

        /// <summary>
        /// Resolve a lightmapped draw material + MPB from the rink-1 source renderer.
        /// Returns false when there is no usable bake (caller uses ambient-only fallback).
        /// </summary>
        internal static bool TryResolve(
            MeshRenderer renderer,
            Material source,
            out Material material,
            out MaterialPropertyBlock block)
        {
            material = source;
            block = null;
            if (renderer == null || source == null)
                return false;

            int lightmapIndex = renderer.lightmapIndex;
            if (lightmapIndex < 0 || lightmapIndex >= 65534)
                return false;

            LightmapData[] lightmaps = LightmapSettings.lightmaps;
            if (lightmaps == null || lightmapIndex >= lightmaps.Length)
                return false;

            LightmapData data = lightmaps[lightmapIndex];
            Texture2D color = data != null ? data.lightmapColor : null;
            if (color == null)
                return false;

            PinStreamingMips(color);
            PinStreamingMips(data.lightmapDir);

            long key = (long)source.GetEntityId().GetHashCode() * 100003L + lightmapIndex;
            if (!LightmappedMaterials.TryGetValue(key, out material) || material == null)
            {
                material = new Material(source);
                LightmappedMaterials[key] = material;
            }
            else
            {
                // TRL mutates rink materials in place — refresh albedo/gloss each resolve.
                material.CopyPropertiesFromMaterial(source);
            }

            material.EnableKeyword("LIGHTMAP_ON");
            if (data.lightmapDir != null)
                material.EnableKeyword("DIRLIGHTMAP_COMBINED");
            else
                material.DisableKeyword("DIRLIGHTMAP_COMBINED");

            block = new MaterialPropertyBlock();
            block.SetTexture("unity_Lightmap", color);
            if (data.lightmapDir != null)
                block.SetTexture("unity_LightmapInd", data.lightmapDir);

            // Combined-mesh UV2 is already atlas-space; force identity ST for batched slices.
            Vector4 st = renderer.isPartOfStaticBatch || IsCombinedMesh(renderer)
                ? new Vector4(1f, 1f, 0f, 0f)
                : renderer.lightmapScaleOffset;
            block.SetVector("unity_LightmapST", st);
            block.SetVector("unity_Lightmap_HDR", ResolveLightmapHdr());
            return true;
        }

        /// <summary>
        /// Material clone with lightmap keywords off so ambient SH is not polluted by
        /// undefined lightmap samples.
        /// </summary>
        internal static Material GetAmbientOnlyMaterial(Material source)
        {
            if (source == null) return null;

            int id = source.GetEntityId().GetHashCode();
            if (!AmbientOnlyMaterials.TryGetValue(id, out Material material) || material == null)
            {
                material = new Material(source);
                AmbientOnlyMaterials[id] = material;
            }
            else
            {
                material.CopyPropertiesFromMaterial(source);
            }

            material.DisableKeyword("LIGHTMAP_ON");
            material.DisableKeyword("DIRLIGHTMAP_COMBINED");
            material.DisableKeyword("LIGHTMAP_SHADOW_MIXING");
            material.DisableKeyword("SHADOWS_SHADOWMASK");
            PinMaterialTextures(material);
            return material;
        }

        /// <summary>
        /// Graphics.DrawMesh does not contribute to Unity texture streaming. Clone ice
        /// shares rink-1 materials whose mips drop when the origin sheet is far from the
        /// camera — that reads as blur on rinks 2–6. Force mip 0 while proxies exist.
        /// </summary>
        internal static void PinMaterialTextures(Material material)
        {
            if (material == null) return;
            PinStreamingMips(material.mainTexture);
            for (int i = 0; i < MaterialTextureProps.Length; i++)
            {
                string prop = MaterialTextureProps[i];
                if (material.HasProperty(prop))
                    PinStreamingMips(material.GetTexture(prop));
            }
        }

        private static void PinStreamingMips(Texture texture)
        {
            if (texture == null) return;
            if (PinnedMips.ContainsKey(texture)) return;

            // Puck's Texture stub has no requestedMipmapLevel property for the C#
            // compiler, but the runtime CoreModule does. mipMapBias only samples
            // among already-resident mips — DrawMesh never reports screen size, so
            // streaming leaves mip 4–10 loaded and bias is a no-op.
            PropertyInfo requested = RequestedMipProp
                ?? texture.GetType().GetProperty("requestedMipmapLevel",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            PinnedMips[texture] = new MipPin
            {
                Requested = requested != null ? requested.GetValue(texture) : null,
                Aniso = texture.anisoLevel
            };
            if (requested != null)
                requested.SetValue(texture, 0);
            if (texture.anisoLevel < 8)
                texture.anisoLevel = 8;

            DisableGlobalStreaming();
        }

        private static void DisableGlobalStreaming()
        {
            if (streamingOverridden || StreamingActiveProp == null) return;
            object current = StreamingActiveProp.GetValue(null);
            streamingWasActive = current is bool b && b;
            StreamingActiveProp.SetValue(null, false);
            streamingOverridden = true;
            if (loggedPin) return;
            loggedPin = true;
            Debug.Log("[PHLPractice] Clone ice: forced mip 0 + streamingMipmapsActive=false (DrawMesh does not feed texture streaming).");
        }

        private static void UnpinStreamingMips()
        {
            foreach (KeyValuePair<Texture, MipPin> pair in PinnedMips)
            {
                if (pair.Key == null) continue;
                PropertyInfo requested = RequestedMipProp
                    ?? pair.Key.GetType().GetProperty("requestedMipmapLevel",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (requested != null && pair.Value.Requested != null)
                    requested.SetValue(pair.Key, pair.Value.Requested);
                pair.Key.anisoLevel = pair.Value.Aniso;
            }
            PinnedMips.Clear();

            if (streamingOverridden && StreamingActiveProp != null)
                StreamingActiveProp.SetValue(null, streamingWasActive);
            streamingOverridden = false;
            loggedPin = false;
        }

        private static Vector4 ResolveLightmapHdr()
        {
            Vector4 global = Shader.GetGlobalVector(LightmapHdrId);
            if (global.sqrMagnitude > 1e-8f)
                return global;

            return QualitySettings.activeColorSpace == ColorSpace.Linear
                ? new Vector4(1f, 1f, 0f, 0f)
                : new Vector4(2f, 1f, 0f, 0f);
        }

        private static bool IsCombinedMesh(MeshRenderer renderer)
        {
            if (renderer == null) return false;
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            Mesh mesh = filter != null ? filter.sharedMesh : null;
            if (mesh == null || mesh.name == null) return false;
            return mesh.name.IndexOf("Combined Mesh", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
