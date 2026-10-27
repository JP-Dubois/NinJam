using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using GLTFast.Export;
using IndusTrial.SceneSync;
using Unity.Pipeline.Commands;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace JpPipelineTest.AssetPreviews
{
    /// <summary>
    /// Exports models and prefabs as GLB for the UP Dashboard's 3D viewer — the asset on its own,
    /// outside any scene:
    ///
    ///   asset_glb   export one model/prefab to Library/AssetPreviews/models/&lt;key&gt;.glb
    ///
    /// Like asset_preview, the dashboard's dev server picks the key (GUID plus a version stamp),
    /// serves the file from disk afterwards, and only asks the Editor again when the key changes.
    /// </summary>
    static class AssetGlbCommands
    {
        static readonly Regex s_Key = new("^[a-f0-9]{32}-[0-9]+$");

        static string ModelDirectory => Path.GetFullPath("Library/AssetPreviews/models");

        [CliCommand("asset_glb", "Export a model or prefab asset (LOD0 only, materials and textures embedded) to Library/AssetPreviews/models/<key>.glb and return its path.",
            Tags = new[] { "assets" })]
        static object Export(
            [CliArg("guid", "Asset GUID, as in its .meta file")] string guid,
            [CliArg("key", "Cache file name: <guid>-<version>")] string key)
        {
            if (!s_Key.IsMatch(key) || !key.StartsWith(guid))
                throw new ArgumentException($"Invalid model key '{key}'");

            var path = Path.Combine(ModelDirectory, key + ".glb");
            if (File.Exists(path)) return new { path, cached = true };

            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(guid));
            if (asset == null) throw new ArgumentException($"Asset {guid} is not a model or prefab");

            Write(asset, path);
            return new { path, cached = false };
        }

        static void Write(GameObject asset, string path)
        {
            Directory.CreateDirectory(ModelDirectory);

            // Instantiate into a preview scene: the asset gets a real hierarchy to export, and
            // the scenes the user has open are never touched.
            var scene = EditorSceneManager.NewPreviewScene();
            Dictionary<Material, Material> standIns = null;
            try
            {
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset, scene);
                instance.transform.localPosition = Vector3.zero;
                KeepFirstLod(instance);
                HideCollisionMeshes(instance);
                standIns = UseLitStandIns(instance);

                var export = new GameObjectExport(
                    new ExportSettings
                    {
                        Format = GltfFormat.Binary,
                        ImageDestination = ImageDestination.MainBuffer,
                        FileConflictResolution = FileConflictResolution.Overwrite,
                    },
                    new GameObjectExportSettings { OnlyActiveInHierarchy = true, DisabledComponents = false });
                export.AddScene(new[] { instance }, asset.name);

                // Write aside and move into place, so the dev server never serves half a file.
                // forceSync: Edit Mode does not pump the async continuations glTFast would wait on.
                var temp = path + ".partial.glb";
                if (!export.SaveToFileAndDispose(temp, forceSync: true).GetAwaiter().GetResult())
                    throw new InvalidOperationException($"glTFast could not export '{asset.name}'");
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
                if (standIns != null)
                    foreach (var standIn in standIns.Values)
                        if (standIn != null) Object.DestroyImmediate(standIn);
            }
        }

        /// <summary>LOD levels overlap in space; disable every renderer that is not part of LOD0.</summary>
        static void KeepFirstLod(GameObject root)
        {
            foreach (var group in root.GetComponentsInChildren<LODGroup>(true))
            {
                var lods = group.GetLODs();
                if (lods.Length < 2) continue;
                var first = new HashSet<Renderer>(lods[0].renderers.Where(r => r != null));
                foreach (var renderer in lods.Skip(1).SelectMany(l => l.renderers))
                    if (renderer != null && !first.Contains(renderer))
                        renderer.enabled = false;
            }
        }

        /// <summary>
        /// Meshes exported from Unreal carry their collision hulls as renderers (UCX_/UBX_/USP_/UCP_
        /// prefixes, or a *_ConvexHulls node) — they would wrap the asset in a second, untextured mesh.
        /// </summary>
        static void HideCollisionMeshes(GameObject root)
        {
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                var name = renderer.name;
                if (name.Contains("ConvexHull") || name.StartsWith("UCX_") || name.StartsWith("UBX_") || name.StartsWith("USP_") || name.StartsWith("UCP_"))
                    renderer.enabled = false;
            }
        }

        // ── Materials ───────────────────────────────────────────────────────────

        /// <summary>Swap Shader Graph materials on the preview copy for URP/Lit stand-ins glTFast can export.</summary>
        static Dictionary<Material, Material> UseLitStandIns(GameObject root)
        {
            var standIns = new Dictionary<Material, Material>();
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                var materials = renderer.sharedMaterials;
                var changed = false;
                for (var i = 0; i < materials.Length; i++)
                {
                    var material = materials[i];
                    if (material == null) continue;
                    if (!standIns.TryGetValue(material, out var standIn))
                        standIns[material] = standIn = LitStandIns.Create(material);
                    if (standIn == null) continue;
                    materials[i] = standIn;
                    changed = true;
                }
                if (changed) renderer.sharedMaterials = materials;
            }
            return standIns;
        }
    }
}
