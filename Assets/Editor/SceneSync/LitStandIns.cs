using UnityEngine;

namespace IndusTrial.SceneSync
{
    /// <summary>
    /// glTFast exports URP/Lit (and Standard) materials; Shader Graphs use their own property names,
    /// so their meshes would come out untextured. This reads what such a material looks like — base
    /// colour, normal map, tint, finish, cut-out — and builds an in-memory URP/Lit stand-in glTFast
    /// understands. Effects a graph computes (moss blend, wind, ORM masks, second layers) have no glTF
    /// equivalent and are flattened to the primary layer.
    ///
    /// Used by scene_sync_mesh (Scene page) and asset_glb (3D viewer). Stand-ins are never saved:
    /// callers destroy them after the export.
    /// </summary>
    public static class LitStandIns
    {
        public const string LitShader = "Universal Render Pipeline/Lit";

        public struct Look
        {
            public Texture BaseMap;
            public Texture NormalMap;
            public Color Tint;
            public float Smoothness;
            public float Metallic;
            public Vector2 Tiling;
            public bool Cutout;
            public bool Transparent;
        }

        /// <summary>
        /// How a non-URP/Lit material looks, in URP/Lit terms. False for URP/Lit itself (glTFast reads
        /// it directly) and for shaders with nothing recognisable to carry over.
        /// </summary>
        public static bool TryDescribe(Material source, out Look look)
        {
            look = new Look { Tint = Color.white, Smoothness = 0.3f, Tiling = Vector2.one };
            if (source == null || source.shader == null || source.shader.name == LitShader) return false;
            var shader = source.shader.name;

            if (shader.Contains("LeartesMasterMaterial"))
            {
                look.BaseMap = Tex(source, "Texture2D_2A1A8040");
                look.NormalMap = Tex(source, "Texture2D_7EA392D1");
                look.Tint = Col(source, "Color_AF14EE56", Color.white);
                look.Smoothness = Num(source, "Vector1_ED619312", look.Smoothness);
                look.Metallic = Num(source, "Vector1_119DBA34", 0);
                look.Cutout = Num(source, "Boolean_783DA2B0", 0) > 0.5f;
                look.Transparent = shader.Contains("TRANSPARENT");
            }
            else if (shader.EndsWith("S_Moss"))
            {
                look.BaseMap = Tex(source, "_BaseMap1");
                look.NormalMap = Tex(source, "_NormalMap1");
                look.Tint = Col(source, "_BaseColor", Color.white);
                var tiling = Num(source, "_BaseTiling", 1);
                look.Tiling = new Vector2(tiling, tiling);
            }
            else if (shader.EndsWith("S_Wind"))
            {
                look.BaseMap = Tex(source, "_BaseMap");
                look.NormalMap = Tex(source, "_NormalMap");
                look.Tint = Col(source, "_BaseColor", Color.white);
                look.Cutout = Num(source, "_OpacityMask", 0) > 0.5f || Num(source, "_UseMat1BaseAlphaAsOpacity", 0) > 0.5f;
            }
            else if (shader.EndsWith("S_MasterTRANSPARENT"))
            {
                look.BaseMap = Tex(source, "_BaseMap");
                look.NormalMap = Tex(source, "_NormalMap");
                look.Tint = Col(source, "_BaseMapTint", Color.white);
                look.Cutout = true;
            }
            else if (shader.EndsWith("S_WaterShader"))
            {
                look.Tint = Col(source, "Color_36218622185947c6a5ae36366d8e21d8", new Color(0.2f, 0.4f, 0.5f));
                look.Smoothness = 0.9f;
                look.Transparent = true;
            }
            else
            {
                // Anything else: the conventional names, if it has them (Standard, URP Simple Lit, …).
                look.BaseMap = Tex(source, "_BaseMap") ?? Tex(source, "_MainTex");
                look.NormalMap = Tex(source, "_BumpMap") ?? Tex(source, "_NormalMap");
                look.Tint = Col(source, "_BaseColor", Col(source, "_Color", Color.white));
                if (look.BaseMap == null && !source.HasProperty("_BaseColor") && !source.HasProperty("_Color")) return false;
            }

            look.Tint.a = 1;
            look.Smoothness = Mathf.Clamp01(look.Smoothness);
            look.Metallic = Mathf.Clamp01(look.Metallic);
            return true;
        }

        /// <summary>A URP/Lit stand-in for `source` (same name, so viewers can match it), or null if none is needed.</summary>
        public static Material Create(Material source)
        {
            if (!TryDescribe(source, out var look)) return null;

            var lit = new Material(Shader.Find(LitShader)) { name = source.name, hideFlags = HideFlags.HideAndDontSave };
            lit.SetColor("_BaseColor", look.Tint);
            if (look.BaseMap != null)
            {
                lit.SetTexture("_BaseMap", look.BaseMap);
                lit.SetTextureScale("_BaseMap", look.Tiling);
            }
            if (look.NormalMap != null)
            {
                lit.SetTexture("_BumpMap", look.NormalMap);
                lit.EnableKeyword("_NORMALMAP");
            }
            lit.SetFloat("_Smoothness", look.Smoothness);
            lit.SetFloat("_Metallic", look.Metallic);
            if (look.Cutout)
            {
                lit.SetFloat("_AlphaClip", 1);
                lit.SetFloat("_Cutoff", 0.5f);
                lit.EnableKeyword("_ALPHATEST_ON");
            }
            else if (look.Transparent)
            {
                lit.SetFloat("_Surface", 1);
                lit.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                lit.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            }
            return lit;
        }

        static Texture Tex(Material m, string name) => m.HasProperty(name) ? m.GetTexture(name) : null;

        static Color Col(Material m, string name, Color fallback) => m.HasProperty(name) ? m.GetColor(name) : fallback;

        static float Num(Material m, string name, float fallback) => m.HasProperty(name) ? m.GetFloat(name) : fallback;
    }
}
