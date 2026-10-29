using System;
using System.IO;
using System.Linq;
using Unity.Pipeline.Commands;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace JpPipelineTest.ScenePreview.Editor
{
    /// <summary>
    /// Builds what the UP Dashboard's "Web player" Scene Preview runs, under Builds/ScenePreview:
    ///
    ///   player/                 a WebGL player holding only a boot scene with ScenePreviewPlayer — built once:
    ///                           Unity -batchmode -quit -projectPath . -executeMethod JpPipelineTest.ScenePreview.Editor.ScenePreviewBuild.BuildPlayer
    ///   bundles/&lt;guid&gt;/scene   a scene as a WebGL AssetBundle, which the player downloads and opens
    ///   bundles/index.json      the scenes built so far, newest first, for the dashboard to list
    ///
    /// scene_preview_bundle rebuilds the active scene's bundle from a running Editor. Bundles are
    /// built from the scene file, so unsaved changes are not in them.
    /// </summary>
    static class ScenePreviewBuild
    {
        const string Root = "Builds/ScenePreview";  // Unity refuses player builds inside Library
        const string BootScene = "Assets/ScenePreview/ScenePreviewBoot.unity";
        static string PlayerDirectory => Path.GetFullPath($"{Root}/player");
        static string BundleDirectory => Path.GetFullPath($"{Root}/bundles");

        [Serializable] class Index { public Entry[] scenes = Array.Empty<Entry>(); }
        [Serializable] class Entry { public string guid; public string name; public string path; public string builtAt; public long version; }

        /// <summary>Batchmode entry point: the player, then a bundle for each scene in the build settings.</summary>
        public static void BuildPlayer()
        {
            var original = EditorUserBuildSettings.activeBuildTarget;
            var originalGroup = BuildPipeline.GetBuildTargetGroup(original);
            try
            {
                EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.WebGL, BuildTarget.WebGL);
                EnsureBootScene();
                WithPreviewSettings(() =>
                {
                    var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                    {
                        scenes = new[] { BootScene },
                        locationPathName = PlayerDirectory,
                        target = BuildTarget.WebGL,
                        options = BuildOptions.None,
                    });
                    if (report.summary.result != BuildResult.Succeeded)
                        throw new Exception($"Scene Preview player build {report.summary.result}: {report.summary.totalErrors} error(s)");
                });
                // File.Exists: a scripts-only copy of a project (built for its player alone) has no scenes.
                foreach (var scene in EditorBuildSettings.scenes.Where(s => s.enabled && File.Exists(s.path)))
                    BuildBundle(scene.path);
            }
            finally
            {
                // Leave the project on the platform it was on: the next Editor session opens as before.
                EditorUserBuildSettings.SwitchActiveBuildTarget(originalGroup, original);
            }
        }

        [CliCommand("scene_preview_bundle", "Build the active scene, as saved on disk, into a WebGL AssetBundle for the UP Dashboard's Scene Preview web player. Returns its guid and version.")]
        static object BundleActiveScene()
        {
            var scene = SceneManager.GetActiveScene();
            if (string.IsNullOrEmpty(scene.path)) throw new Exception("The active scene was never saved");
            var entry = BuildBundle(scene.path);
            return new { entry.guid, entry.name, entry.version, unsavedChanges = scene.isDirty };
        }

        static Entry BuildBundle(string scenePath)
        {
            var guid = AssetDatabase.AssetPathToGUID(scenePath);
            var directory = Path.Combine(BundleDirectory, guid);
            Directory.CreateDirectory(directory);
            WithPreviewSettings(() =>
            {
                var manifest = BuildPipeline.BuildAssetBundles(directory,
                    new[] { new AssetBundleBuild { assetBundleName = "scene", assetNames = new[] { scenePath } } },
                    BuildAssetBundleOptions.ChunkBasedCompression, BuildTarget.WebGL);
                if (!manifest) throw new Exception($"Building the Scene Preview bundle for {scenePath} failed: see the Editor log");
            });

            var entry = new Entry
            {
                guid = guid,
                name = Path.GetFileNameWithoutExtension(scenePath),
                path = scenePath,
                builtAt = DateTime.UtcNow.ToString("o"),
                version = DateTime.UtcNow.Ticks,
            };
            var indexPath = Path.Combine(BundleDirectory, "index.json");
            var index = File.Exists(indexPath) ? JsonUtility.FromJson<Index>(File.ReadAllText(indexPath)) : new Index();
            index.scenes = index.scenes.Where(s => s.guid != guid).Prepend(entry).ToArray();
            File.WriteAllText(indexPath, JsonUtility.ToJson(index, true));
            return entry;
        }

        /// <summary>A scene with only the ScenePreview object, and a camera to clear the canvas until a scene loads.</summary>
        static void EnsureBootScene()
        {
            if (File.Exists(BootScene)) return;
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("ScenePreview").AddComponent<ScenePreviewPlayer>();
            var camera = new GameObject("Boot Camera").AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.12f, 0.12f, 0.12f);
            EditorSceneManager.SaveScene(scene, BootScene);
        }

        /// <summary>
        /// The player holds no content of its own, so nothing may be stripped on the strength of
        /// "unused in the build": engine code, lightmap and fog shader variants. Restored afterwards.
        /// </summary>
        static void WithPreviewSettings(Action build)
        {
            var webgl = NamedBuildTarget.WebGL;
            var compression = PlayerSettings.WebGL.compressionFormat;
            var stripEngineCode = PlayerSettings.stripEngineCode;
            var stripping = PlayerSettings.GetManagedStrippingLevel(webgl);
            var graphics = new SerializedObject(GraphicsSettings.GetGraphicsSettings());
            var lightmapStripping = graphics.FindProperty("m_LightmapStripping").intValue;
            var fogStripping = graphics.FindProperty("m_FogStripping").intValue;
            try
            {
                // Served by the Vite dev server, which sends no Content-Encoding for .br/.gz files.
                PlayerSettings.WebGL.compressionFormat = WebGLCompressionFormat.Disabled;
                PlayerSettings.stripEngineCode = false;
                // Setting it writes an explicit entry to ProjectSettings even at its default: only when needed.
                if (stripping != ManagedStrippingLevel.Minimal) PlayerSettings.SetManagedStrippingLevel(webgl, ManagedStrippingLevel.Minimal);
                SetStripping(graphics, 1, 1);  // Custom: keep the modes ticked in Graphics settings (all of them here)
                build();
            }
            finally
            {
                PlayerSettings.WebGL.compressionFormat = compression;
                PlayerSettings.stripEngineCode = stripEngineCode;
                if (stripping != ManagedStrippingLevel.Minimal) PlayerSettings.SetManagedStrippingLevel(webgl, stripping);
                SetStripping(graphics, lightmapStripping, fogStripping);
            }
        }

        static void SetStripping(SerializedObject graphics, int lightmap, int fog)
        {
            graphics.FindProperty("m_LightmapStripping").intValue = lightmap;
            graphics.FindProperty("m_FogStripping").intValue = fog;
            graphics.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
