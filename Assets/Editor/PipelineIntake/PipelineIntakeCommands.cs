using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Unity.Pipeline;
using Unity.Pipeline.Commands;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace JpPipelineTest.PipelineIntake
{
    /// <summary>
    /// Import and optimize jobs for the UP Dashboard's TA project (Phase 3):
    ///
    ///   intake_import      copy files sent from Blender into a staging folder and import them
    ///   optimize_model     turn on Mesh LODs, colliders or lightmap UVs on a model's importer
    ///   optimize_texture   set a texture's import max size
    ///
    /// The dashboard calls them through /api/exec, usually as detached jobs: they report their
    /// steps through CliProgress and stop between files when the job is cancelled.
    /// </summary>
    static class PipelineIntakeCommands
    {
        static readonly HashSet<string> s_ModelExtensions = new(StringComparer.OrdinalIgnoreCase)
            { ".fbx", ".obj", ".dae", ".gltf", ".glb" };

        static readonly HashSet<string> s_TextureExtensions = new(StringComparer.OrdinalIgnoreCase)
            { ".png", ".jpg", ".jpeg", ".tga", ".psd", ".tif", ".tiff", ".exr", ".hdr", ".bmp", ".gif" };

        static readonly string[] s_Jobs = { "lods", "collider", "lightmap-uvs" };

        /// <summary>LOD1..LOD9 in a mesh name (Rock_LOD1, rock_lod2) marks that LOD level.</summary>
        static readonly Regex s_LodName = new(@"LOD([0-9])(?![0-9])", RegexOptions.IgnoreCase);

        const int k_MaxLodLevels = 8;

        [CliCommand("intake_import", "Copy files (absolute paths) into a folder under Assets/ and import them: models at scale 1 with embedded materials, textures at the given max size. Returns each model's LOD triangles, UV sets, lightmap UVs and collider, each texture's imported size, and the import's warnings and errors.",
            Tags = new[] { "assets/import" }, Effect = CommandEffect.Additive)]
        static object IntakeImport(
            [CliArg("sources", "Absolute paths of the files to copy in", Required = true)] string[] sources,
            [CliArg("dest", "Folder under Assets/ to copy them to, e.g. Assets/_Intake/rock/v2", Required = true)] string dest,
            [CliArg("textureMaxSize", "Max size for imported textures (32-16384, power of two)")] int textureMaxSize = 2048)
        {
            if (sources == null || sources.Length == 0)
                throw new ArgumentException("sources: give at least one file to import");
            dest = ValidateAssetPath(dest, "dest");
            if (dest == "Assets")
                throw new ArgumentException("dest: give a folder under Assets/, not Assets itself");
            ValidateMaxSize(textureMaxSize, "textureMaxSize");

            var files = sources.Select(ValidateSource).ToArray();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
                if (!names.Add(Path.GetFileName(file)))
                    throw new ArgumentException($"sources: two files are named {Path.GetFileName(file)}; they would overwrite each other in {dest}");

            // Textures first, so models' embedded materials find them.
            var assetPaths = files
                .Select(file => dest + "/" + Path.GetFileName(file))
                .OrderBy(path => s_TextureExtensions.Contains(Path.GetExtension(path)) ? 0 : 1)
                .ToArray();
            var sourceOf = files.ToDictionary(file => dest + "/" + Path.GetFileName(file));

            using var log = new ImportLog(assetPaths);
            var models = new List<object>();
            var textures = new List<object>();
            try
            {
                EnsureFolder(dest);

                for (var i = 0; i < assetPaths.Length; i++)
                {
                    PipelineCancellation.ThrowIfCancellationRequested();
                    var path = assetPaths[i];
                    CliProgress.Report("Intake import", $"Importing {Path.GetFileName(path)}", i, assetPaths.Length);

                    File.Copy(sourceOf[path], Path.GetFullPath(path), true);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);

                    switch (AssetImporter.GetAtPath(path))
                    {
                        case ModelImporter model:
                            if (ApplyModelPreset(model)) model.SaveAndReimport();
                            models.Add(ModelFacts(path, log));
                            break;
                        case TextureImporter texture:
                            if (texture.maxTextureSize != textureMaxSize)
                            {
                                texture.maxTextureSize = textureMaxSize;
                                texture.SaveAndReimport();
                            }
                            textures.Add(TextureFacts(path));
                            break;
                        case null:
                            log.Error($"{path} was copied but Unity didn't import it");
                            break;
                        default:
                            // Scripted importers (glTFast for .gltf/.glb): no import settings to set.
                            var main = AssetDatabase.LoadMainAssetAtPath(path);
                            if (main is GameObject) models.Add(ModelFacts(path, log));
                            else if (main is Texture2D) textures.Add(TextureFacts(path));
                            else log.Warning($"{path} was imported but isn't a model or a texture");
                            break;
                    }
                }
            }
            finally
            {
                CliProgress.Clear();
            }

            return new { dest, models, textures, warnings = log.Warnings, errors = log.Errors };
        }

        [CliCommand("optimize_model", "On a model's importer, turn on Mesh LOD generation (lods), generated colliders (collider) or lightmap UVs (lightmap-uvs), reimport it and return its LOD triangles, UV sets, lightmap UVs and collider.",
            Tags = new[] { "assets/import" }, Effect = CommandEffect.Idempotent)]
        static object OptimizeModel(
            [CliArg("assetPath", "Model under Assets/, e.g. Assets/Models/Rock.fbx", Required = true)] string assetPath,
            [CliArg("jobs", "Any of: lods, collider, lightmap-uvs", Required = true)] string[] jobs,
            [CliArg("lodLevels", "For the lods job: most LOD levels to generate below LOD0 (1-8); 3 gives LOD0-LOD3")] int lodLevels = 3)
        {
            assetPath = ValidateExistingAsset(assetPath, "assetPath");
            if (AssetImporter.GetAtPath(assetPath) is not ModelImporter importer)
                throw new ArgumentException($"assetPath: {assetPath} isn't imported as a model (no ModelImporter)");

            if (jobs == null || jobs.Length == 0)
                throw new ArgumentException($"jobs: give at least one of {string.Join(", ", s_Jobs)}");
            foreach (var job in jobs)
                if (!s_Jobs.Contains(job))
                    throw new ArgumentException($"jobs: unknown job '{job}'; use {string.Join(", ", s_Jobs)}");
            if (jobs.Contains("lods") && (lodLevels < 1 || lodLevels > k_MaxLodLevels))
                throw new ArgumentException($"lodLevels: {lodLevels} is out of range (1-{k_MaxLodLevels})");

            foreach (var job in jobs.Distinct())
            {
                switch (job)
                {
                    case "lods":
                        // Unity 6 Mesh LOD: the importer generates the LOD chain inside each mesh.
                        // maximumMeshLod is the highest LOD index, so lodLevels 3 gives LOD0-LOD3.
                        // Meshes too simple to decimate get fewer levels.
                        importer.generateMeshLods = true;
                        importer.maximumMeshLod = lodLevels;
                        break;
                    case "collider":
                        importer.addCollider = true;
                        break;
                    case "lightmap-uvs":
                        importer.generateSecondaryUV = true;
                        break;
                }
            }

            using var log = new ImportLog(new[] { assetPath });
            try
            {
                CliProgress.Report("Optimize model", $"Reimporting {Path.GetFileName(assetPath)}", 0, 1);
                importer.SaveAndReimport();
            }
            finally
            {
                CliProgress.Clear();
            }

            var facts = ModelFacts(assetPath, log);
            return new
            {
                facts.assetPath, facts.lodTriangles, facts.uvSets, facts.hasLightmapUVs, facts.hasCollider,
                warnings = log.Warnings, errors = log.Errors,
            };
        }

        [CliCommand("optimize_texture", "Set a texture's import max size, reimport it and return its imported width and height.",
            Tags = new[] { "assets/import" }, Effect = CommandEffect.Idempotent)]
        static object OptimizeTexture(
            [CliArg("assetPath", "Texture under Assets/, e.g. Assets/Textures/Rock_D.png", Required = true)] string assetPath,
            [CliArg("maxSize", "Max size (32-16384, power of two)", Required = true)] int maxSize)
        {
            assetPath = ValidateExistingAsset(assetPath, "assetPath");
            ValidateMaxSize(maxSize, "maxSize");
            if (AssetImporter.GetAtPath(assetPath) is not TextureImporter importer)
                throw new ArgumentException($"assetPath: {assetPath} isn't imported as a texture (no TextureImporter)");

            if (importer.maxTextureSize != maxSize)
            {
                importer.maxTextureSize = maxSize;
                importer.SaveAndReimport();
            }
            return TextureFacts(assetPath);
        }

        // ---------------------------------------------------------------- facts

        sealed class ModelInfo
        {
            public string assetPath;
            public int[] lodTriangles;
            public int uvSets;
            public bool hasLightmapUVs;
            public bool hasCollider;
        }

        static ModelInfo ModelFacts(string assetPath, ImportLog log)
        {
            var importer = AssetImporter.GetAtPath(assetPath) as ModelImporter;
            var meshes = AssetDatabase.LoadAllAssetsAtPath(assetPath).OfType<Mesh>().ToArray();
            if (meshes.Length == 0) log.Warning($"{assetPath} has no meshes");

            // Separate LOD meshes (_LOD1.._LOD9, e.g. from Blender) win; otherwise Unity's generated Mesh LODs.
            var named = meshes.Any(mesh => LevelOf(mesh) > 0);
            var lod0 = named ? meshes.Where(mesh => LevelOf(mesh) == 0).ToArray() : meshes;
            int[] lodTriangles;
            if (named)
            {
                lodTriangles = meshes
                    .GroupBy(LevelOf)
                    .OrderBy(group => group.Key)
                    .Select(group => group.Sum(mesh => Triangles(mesh, 0)))
                    .ToArray();
            }
            else if (meshes.Length > 0)
            {
                var levels = meshes.Max(mesh => Math.Max(1, mesh.lodCount));
                lodTriangles = Enumerable.Range(0, levels)
                    .Select(level => meshes.Sum(mesh => Triangles(mesh, Math.Min(level, Math.Max(1, mesh.lodCount) - 1))))
                    .ToArray();
            }
            else
            {
                lodTriangles = Array.Empty<int>();
            }

            return new ModelInfo
            {
                assetPath = assetPath,
                lodTriangles = lodTriangles,
                uvSets = lod0.Length == 0 ? 0 : lod0.Min(UvSets),
                hasLightmapUVs = (importer != null && importer.generateSecondaryUV)
                    || (lod0.Length > 0 && lod0.All(mesh => mesh.HasVertexAttribute(VertexAttribute.TexCoord1))),
                hasCollider = importer != null && importer.addCollider,
            };
        }

        static object TextureFacts(string assetPath)
        {
            var texture = AssetDatabase.LoadAssetAtPath<Texture>(assetPath);
            if (texture == null) throw new InvalidOperationException($"{assetPath} didn't import as a texture");
            return new { assetPath, width = texture.width, height = texture.height };
        }

        static int LevelOf(Mesh mesh)
        {
            var match = s_LodName.Match(mesh.name);
            return match.Success ? match.Groups[1].Value[0] - '0' : 0;
        }

        /// <summary>Triangles in one Mesh LOD level of a mesh (level 0 for meshes without Mesh LODs).</summary>
        static int Triangles(Mesh mesh, int level)
        {
            var triangles = 0;
            for (var submesh = 0; submesh < mesh.subMeshCount; submesh++)
            {
                if (mesh.GetTopology(submesh) != MeshTopology.Triangles) continue;
                var indices = mesh.lodCount > 1 ? (long)mesh.GetLod(submesh, level).indexCount : (long)mesh.GetIndexCount(submesh);
                triangles += (int)(indices / 3);
            }
            return triangles;
        }

        static int UvSets(Mesh mesh)
        {
            var count = 0;
            for (var channel = 0; channel < 8; channel++)
                if (mesh.HasVertexAttribute(VertexAttribute.TexCoord0 + channel)) count++;
            return count;
        }

        // ---------------------------------------------------------------- import settings

        /// <summary>The project's usual model settings: scale 1 (file scale on), materials kept embedded.</summary>
        static bool ApplyModelPreset(ModelImporter importer)
        {
            var changed = false;
            if (!Mathf.Approximately(importer.globalScale, 1f)) { importer.globalScale = 1f; changed = true; }
            if (!importer.useFileScale) { importer.useFileScale = true; changed = true; }
            if (importer.materialImportMode != ModelImporterMaterialImportMode.ImportViaMaterialDescription)
            {
                importer.materialImportMode = ModelImporterMaterialImportMode.ImportViaMaterialDescription;
                changed = true;
            }
            if (importer.materialLocation != ModelImporterMaterialLocation.InPrefab)
            {
                importer.materialLocation = ModelImporterMaterialLocation.InPrefab;
                changed = true;
            }
            return changed;
        }

        static void EnsureFolder(string folder)
        {
            var parts = folder.Split('/');
            var current = parts[0];
            for (var i = 1; i < parts.Length; i++)
            {
                var next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                {
                    if (File.Exists(next)) throw new ArgumentException($"dest: {next} is a file, not a folder");
                    if (Directory.Exists(next)) AssetDatabase.ImportAsset(next, ImportAssetOptions.ForceSynchronousImport);
                    else AssetDatabase.CreateFolder(current, parts[i]);
                    if (!AssetDatabase.IsValidFolder(next)) throw new InvalidOperationException($"Couldn't create the folder {next}");
                }
                current = next;
            }
        }

        // ---------------------------------------------------------------- validation

        /// <summary>A project path under Assets/ with forward slashes and no '..', '.' or empty segments.</summary>
        static string ValidateAssetPath(string path, string arg)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException($"{arg}: a path under Assets/ is required");
            var normalized = path.Replace('\\', '/').TrimEnd('/');
            if (Path.IsPathRooted(normalized) || !(normalized == "Assets" || normalized.StartsWith("Assets/", StringComparison.Ordinal)))
                throw new ArgumentException($"{arg}: '{path}' must be a project path under Assets/");
            if (normalized.Split('/').Any(segment => segment.Length == 0 || segment == "." || segment == ".."))
                throw new ArgumentException($"{arg}: '{path}' must not contain '..', '.' or empty segments");
            if (normalized.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException($"{arg}: '{path}' contains characters that aren't allowed in a path");
            return normalized;
        }

        static string ValidateExistingAsset(string path, string arg)
        {
            var normalized = ValidateAssetPath(path, arg);
            if (!File.Exists(Path.GetFullPath(normalized)))
                throw new ArgumentException($"{arg}: no file at {normalized}");
            return normalized;
        }

        static string ValidateSource(string source)
        {
            if (string.IsNullOrWhiteSpace(source))
                throw new ArgumentException("sources: an entry is empty");
            if (!Path.IsPathRooted(source))
                throw new ArgumentException($"sources: '{source}' must be an absolute path");
            if (source.Split('/', '\\').Any(segment => segment == ".."))
                throw new ArgumentException($"sources: '{source}' must not contain '..'");
            if (!File.Exists(source))
                throw new ArgumentException($"sources: no file at {source}");
            var extension = Path.GetExtension(source);
            if (!s_ModelExtensions.Contains(extension) && !s_TextureExtensions.Contains(extension))
                throw new ArgumentException($"sources: {Path.GetFileName(source)} isn't a model ({string.Join(", ", s_ModelExtensions)}) or a texture ({string.Join(", ", s_TextureExtensions)})");
            return source;
        }

        static void ValidateMaxSize(int size, string arg)
        {
            if (size < 32 || size > 16384 || (size & (size - 1)) != 0)
                throw new ArgumentException($"{arg}: {size} must be a power of two from 32 to 16384");
        }

        // ---------------------------------------------------------------- import log

        /// <summary>
        /// Warnings and errors logged while it is alive that name one of the given assets (by path
        /// or file name). Threaded, since imports can log off the main thread.
        /// </summary>
        sealed class ImportLog : IDisposable
        {
            readonly string[] m_Keys;
            readonly object m_Lock = new();
            readonly HashSet<string> m_Seen = new();
            readonly List<string> m_Warnings = new();
            readonly List<string> m_Errors = new();

            public ImportLog(IEnumerable<string> assetPaths)
            {
                m_Keys = assetPaths.SelectMany(path => new[] { path, Path.GetFileName(path) }).Distinct().ToArray();
                Application.logMessageReceivedThreaded += OnLog;
            }

            public string[] Warnings { get { lock (m_Lock) return m_Warnings.ToArray(); } }
            public string[] Errors { get { lock (m_Lock) return m_Errors.ToArray(); } }

            public void Warning(string message) => Add(m_Warnings, message);
            public void Error(string message) => Add(m_Errors, message);

            void OnLog(string message, string stackTrace, LogType type)
            {
                if (type == LogType.Log) return;
                if (!m_Keys.Any(key => Mentions(message, key) || Mentions(stackTrace, key))) return;
                Add(type == LogType.Warning ? m_Warnings : m_Errors, message);
            }

            static bool Mentions(string text, string key) =>
                !string.IsNullOrEmpty(text) && text.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0;

            void Add(List<string> list, string message)
            {
                lock (m_Lock)
                    if (m_Seen.Add(message)) list.Add(message);
            }

            public void Dispose() => Application.logMessageReceivedThreaded -= OnLog;
        }
    }
}
