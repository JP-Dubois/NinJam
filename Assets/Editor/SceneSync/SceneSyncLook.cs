using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace IndusTrial.SceneSync
{
    /// <summary>
    /// What the browser needs, beyond geometry and lights, to look like URP's Game view:
    /// the Procedural skybox's parameters and the post-processing the main camera applies.
    /// Part of scene_sync_snapshot's environment.
    /// </summary>
    static class SceneSyncLook
    {
        static float[] C(Color c) => new[] { c.r, c.g, c.b };

        /// <summary>The skybox material's shader and, for Skybox/Procedural, the values its shader reads.</summary>
        public static object Sky()
        {
            var sky = RenderSettings.skybox;
            if (sky == null) return null;
            float F(string name, float fallback) => sky.HasProperty(name) ? sky.GetFloat(name) : fallback;
            return new
            {
                shader = sky.shader != null ? sky.shader.name : null,
                sunDisk = sky.IsKeywordEnabled("_SUNDISK_NONE") ? 0 : sky.IsKeywordEnabled("_SUNDISK_SIMPLE") ? 1 : 2,
                sunSize = F("_SunSize", 0.04f),
                sunSizeConvergence = F("_SunSizeConvergence", 5f),
                atmosphereThickness = F("_AtmosphereThickness", 1f),
            };
        }

        /// <summary>
        /// The global Volumes' overrides, lowest priority first so higher ones win, as URP blends
        /// them at full weight. Null when the main camera renders no post-processing.
        /// </summary>
        public static object Post()
        {
            var camera = Camera.main;
            if (camera == null || !camera.TryGetComponent(out UniversalAdditionalCameraData data) || !data.renderPostProcessing) return null;

            string tonemapping = "none";
            float postExposure = 0, contrast = 0, saturation = 0;
            var colorFilter = Color.white;
            float bloomIntensity = 0, bloomThreshold = 0.9f, bloomScatter = 0.7f;
            var bloomTint = Color.white;

            var volumes = Object.FindObjectsByType<Volume>(FindObjectsSortMode.None)
                .Where(v => v.isActiveAndEnabled && v.isGlobal && v.sharedProfile != null && v.weight > 0)
                .OrderBy(v => v.priority);
            foreach (var volume in volumes)
            {
                var profile = volume.sharedProfile;
                if (profile.TryGet(out Tonemapping t) && t.active && t.mode.overrideState)
                    tonemapping = t.mode.value.ToString().ToLowerInvariant();
                if (profile.TryGet(out ColorAdjustments c) && c.active)
                {
                    if (c.postExposure.overrideState) postExposure = c.postExposure.value;
                    if (c.contrast.overrideState) contrast = c.contrast.value;
                    if (c.saturation.overrideState) saturation = c.saturation.value;
                    if (c.colorFilter.overrideState) colorFilter = c.colorFilter.value;
                }
                if (profile.TryGet(out Bloom b) && b.active)
                {
                    if (b.intensity.overrideState) bloomIntensity = b.intensity.value;
                    if (b.threshold.overrideState) bloomThreshold = b.threshold.value;
                    if (b.scatter.overrideState) bloomScatter = b.scatter.value;
                    if (b.tint.overrideState) bloomTint = b.tint.value;
                }
            }

            return new
            {
                tonemapping,
                postExposure, contrast, saturation, colorFilter = C(colorFilter),
                bloom = new { intensity = bloomIntensity, threshold = bloomThreshold, scatter = bloomScatter, tint = C(bloomTint) },
            };
        }
    }
}
