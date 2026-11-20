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
                EnsurePreviewQualityLevel();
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

        /// <summary>
        /// Batchmode entry point for the bundles alone (the player is built separately, from a scripts-only copy):
        /// the shared shader bundle, then each enabled build-settings scene.
        /// Unity -batchmode -quit -projectPath . -executeMethod JpPipelineTest.ScenePreview.Editor.ScenePreviewBuild.BuildBundles
        /// </summary>
        public static void BuildBundles()
        {
            Debug.Log($"[ScenePreview] shared shaders: {JsonUtility.ToJson(BundleSharedShaders())}");
            foreach (var scene in EditorBuildSettings.scenes.Where(s => s.enabled && File.Exists(s.path)))
                Debug.Log($"[ScenePreview] scene bundle: {BuildBundle(scene.path).name}");
        }

        [CliCommand("scene_preview_bundle", "Build the active scene, as saved on disk, into a WebGL AssetBundle for the UP Dashboard's Scene Preview web player. Returns its guid and version.")]
        static object BundleActiveScene()
        {
            var scene = SceneManager.GetActiveScene();
            if (string.IsNullOrEmpty(scene.path)) throw new Exception("The active scene was never saved");
            var entry = BuildBundle(scene.path);
            return new { entry.guid, entry.name, entry.version, unsavedChanges = scene.isDirty };
        }

        [CliCommand("scene_preview_bundle_path", "Build a saved scene, by path, into a WebGL AssetBundle for the UP Dashboard's Scene Preview web player, without opening it or touching the Editor's open scenes. Returns its guid and version.")]
        static object BundleScenePath(
            [CliArg("path", "Scene asset path under Assets/, e.g. Assets/_Intake/_Review/abc123/Stage.unity")] string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required: a scene under Assets/, e.g. Assets/_Intake/_Review/abc123/Stage.unity");
            path = path.Replace('\\', '/');
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) || path.Split('/').Contains(".."))
                throw new ArgumentException($"{path} is not under Assets/");
            if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{path} is not a scene (.unity)");
            if (!File.Exists(path)) throw new ArgumentException($"No scene at {path}");

            // A scene written while the Editor wasn't looking (e.g. a review stage) isn't imported yet: import its
            // folder, which holds the dependencies written with it. Scoped to that folder, so no script recompile.
            if (string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets)))
                AssetDatabase.ImportAsset(Path.GetDirectoryName(path).Replace('\\', '/'), ImportAssetOptions.ImportRecursive);
            if (string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets)))
                throw new ArgumentException($"{path} could not be imported as an asset");

            // Built from the file: the scene isn't opened, and the active and open scenes stay as they are.
            var entry = BuildBundle(path);
            return new { entry.guid, entry.name, entry.version };
        }

        /// <summary>Model assets the web player can place (Swap in ScenePreviewPlayer.cs).</summary>
        static readonly string[] k_PlaceableExtensions = { ".prefab", ".fbx", ".obj", ".blend" };
        static string AssetDirectory => Path.GetFullPath($"{Root}/assets");

        // ── Shared shaders: one bundle every prop bundle depends on ──
        //
        // Shaders are most of a prop bundle (one Shader Graph can be ~10 MB of WebGL variants), and every
        // prop carried its own copy. They now live in one bundle, built once: every shader the project's
        // materials use, plus a ShaderVariantCollection of those materials' keywords — Unity only compiles
        // the shader_feature variants that something in the build uses, and props are built later, alone.
        // Each prop is then built together with this bundle's definition, so Unity links to it instead of
        // copying the shaders; the shader cache makes that rebuild of the shared part cheap.

        const string SharedShadersBundle = "scene-preview-shaders";
        const string SharedVariantsAsset = "Assets/ScenePreview/Generated/ScenePreviewShaders.shadervariants";
        static string SharedDirectory => Path.GetFullPath($"{Root}/shaders");
        static string SharedIndexPath => Path.Combine(SharedDirectory, "shaders.json");

        [Serializable] class SharedIndex { public long version; public string[] assets = Array.Empty<string>(); }

        [CliCommand("scene_preview_shader_bundle", "Build the Scene Preview's shared WebGL shader bundle (every shader the project's materials use, with their variants) that prop bundles depend on. Clears the prop bundles built against the previous one.")]
        static object BundleSharedShaders()
        {
            var started = DateTime.UtcNow;
            var materials = AssetDatabase.FindAssets("t:Material", new[] { "Assets" })
                .Select(guid => AssetDatabase.LoadAssetAtPath<Material>(AssetDatabase.GUIDToAssetPath(guid)))
                .Where(m => m && m.shader)
                .ToList();

            // The variants the materials need: their local keywords, for URP's pass types.
            var variants = new ShaderVariantCollection();
            foreach (var material in materials)
                foreach (var pass in new[] { PassType.ScriptableRenderPipeline, PassType.ScriptableRenderPipelineDefaultUnlit })
                {
                    try { variants.Add(new ShaderVariantCollection.ShaderVariant(material.shader, pass, material.shaderKeywords)); }
                    catch (ArgumentException) { /* the shader has no such pass, or no such keyword combination */ }
                }
            Directory.CreateDirectory(Path.GetDirectoryName(SharedVariantsAsset));
            AssetDatabase.DeleteAsset(SharedVariantsAsset);
            AssetDatabase.CreateAsset(variants, SharedVariantsAsset);

            // Shaders with a file (project or package): built-in ones can't be bundled, the player has them.
            var shaders = materials.Select(m => AssetDatabase.GetAssetPath(m.shader))
                .Where(p => !string.IsNullOrEmpty(p) && (p.StartsWith("Assets/") || p.StartsWith("Packages/")))
                .Distinct().OrderBy(p => p, StringComparer.Ordinal).ToList();
            var index = new SharedIndex { version = DateTime.UtcNow.Ticks, assets = shaders.Append(SharedVariantsAsset).ToArray() };

            if (Directory.Exists(SharedDirectory)) Directory.Delete(SharedDirectory, true);
            Directory.CreateDirectory(SharedDirectory);
            WithPreviewSettings(() =>
            {
                var manifest = BuildPipeline.BuildAssetBundles(SharedDirectory, new[] { SharedShadersDefinition(index) },
                    BuildAssetBundleOptions.ChunkBasedCompression, BuildTarget.WebGL);
                if (!manifest) throw new Exception("Building the Scene Preview shader bundle failed: see the Editor log");
            });
            File.WriteAllText(SharedIndexPath, JsonUtility.ToJson(index, true));
            // Props built against the previous shader bundle may point at shaders it no longer has.
            if (Directory.Exists(AssetDirectory)) Directory.Delete(AssetDirectory, true);

            var file = Path.Combine(SharedDirectory, SharedShadersBundle);
            return new
            {
                version = index.version, materials = materials.Count, shaders = shaders.Count, variants = variants.variantCount,
                size = new FileInfo(file).Length, seconds = (DateTime.UtcNow - started).TotalSeconds,
            };
        }

        static AssetBundleBuild SharedShadersDefinition(SharedIndex index) =>
            new AssetBundleBuild { assetBundleName = SharedShadersBundle, assetNames = index.assets };

        [CliCommand("scene_preview_asset_bundle", "Build one prefab or model into its own WebGL AssetBundle for the Scene Preview web player, under Builds/ScenePreview/assets/<key>/prop-<key>, depending on the shared shader bundle (scene_preview_shader_bundle). Cached per key (GUID + mtime, computed by the caller).")]
        static object BundleAsset(
            [CliArg("path", "Asset path, e.g. Assets/Art/Props/Prefabs/Firepot_01_Prefab.prefab")] string path,
            [CliArg("key", "Cache key: <guid>-<mtime>")] string key)
        {
            if (!k_PlaceableExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
                throw new Exception($"{path} is not a prefab or model");
            if (AssetDatabase.LoadAssetAtPath<GameObject>(path) == null) throw new Exception($"No model at {path}");
            if (string.IsNullOrEmpty(key) || key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new Exception("Invalid key");
            if (!File.Exists(SharedIndexPath)) throw new Exception("Build the shared shader bundle first: scene_preview_shader_bundle");
            var shared = JsonUtility.FromJson<SharedIndex>(File.ReadAllText(SharedIndexPath));

            var directory = Path.Combine(AssetDirectory, key);
            // Not the folder's name: Unity names the build's manifest bundle after the folder.
            var bundleName = $"prop-{key}";
            var file = Path.Combine(directory, bundleName);
            var started = DateTime.UtcNow;
            if (!File.Exists(file))
            {
                Directory.CreateDirectory(directory);
                // Named after the key: two bundles with the same name can't be loaded side by side. Built with the
                // shared bundle's definition, so its shaders become a dependency instead of a copy.
                WithPreviewSettings(() =>
                {
                    var manifest = BuildPipeline.BuildAssetBundles(directory,
                        new[] { SharedShadersDefinition(shared), new AssetBundleBuild { assetBundleName = bundleName, assetNames = new[] { path } } },
                        BuildAssetBundleOptions.ChunkBasedCompression, BuildTarget.WebGL);
                    if (!manifest) throw new Exception($"Building the Scene Preview bundle for {path} failed: see the Editor log");
                });
                // The shared bundle written alongside is the one already built: keep only the prop.
                foreach (var extra in new[] { SharedShadersBundle, SharedShadersBundle + ".manifest" })
                    File.Delete(Path.Combine(directory, extra));
            }
            return new { key, path, size = new FileInfo(file).Length, sharedVersion = shared.version, seconds = (DateTime.UtcNow - started).TotalSeconds };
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

        /// <summary>
        /// The player switches to this quality level at startup (ScenePreviewPlayer.ApplyPreviewQuality). A level ships,
        /// with its URP asset, only if WebGL isn't among its excluded platforms: check before building, without
        /// changing QualitySettings.
        /// </summary>
        const string PreviewQualityLevel = "PC High";

        static void EnsurePreviewQualityLevel()
        {
            var levels = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/QualitySettings.asset")[0]).FindProperty("m_QualitySettings");
            for (var i = 0; i < levels.arraySize; i++)
            {
                var level = levels.GetArrayElementAtIndex(i);
                if (level.FindPropertyRelative("name").stringValue != PreviewQualityLevel) continue;
                var excluded = level.FindPropertyRelative("excludedTargetPlatforms");
                for (var j = 0; j < excluded.arraySize; j++)
                    if (excluded.GetArrayElementAtIndex(j).stringValue == "WebGL")
                        throw new Exception($"Quality level \"{PreviewQualityLevel}\" excludes WebGL: the Scene Preview player wouldn't ship it");
                var pipeline = level.FindPropertyRelative("customRenderPipeline").objectReferenceValue;
                if (!pipeline)
                    throw new Exception($"Quality level \"{PreviewQualityLevel}\" has no render pipeline asset");
                Debug.Log($"[ScenePreview] the player ships quality level \"{PreviewQualityLevel}\" with {AssetDatabase.GetAssetPath(pipeline)}");
                return;
            }
            throw new Exception($"There is no \"{PreviewQualityLevel}\" quality level for the Scene Preview player to switch to");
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
