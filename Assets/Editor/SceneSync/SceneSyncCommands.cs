using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using GLTFast.Export;
using Unity.Pipeline.Commands;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace IndusTrial.SceneSync
{
    /// <summary>
    /// Lets a browser (the UP Dashboard Scene page) render, navigate and edit the open scenes itself,
    /// with no video or image stream:
    ///
    ///   scene_sync_version       cheap change counter the browser polls
    ///   scene_sync_snapshot      hierarchy, local transforms, lights, environment, and a mesh key per renderer
    ///   scene_sync_mesh          exports one mesh + its materials to a cached GLB (glTFast), once per key
    ///   scene_sync_set_transform applies a transform edit made in the browser, with Undo
    ///
    /// Ids are EntityIds as decimal strings — they exceed 2^53, so JSON numbers would lose them in JS.
    /// Transforms are sent in Unity space; the browser converts to glTF's right-handed space the
    /// same way glTFast does (negate X), so exported meshes and transforms line up.
    /// </summary>
    [InitializeOnLoad]
    static class SceneSyncCommands
    {
        /// <summary>Changes on every domain reload, so clients know ids and versions restarted.</summary>
        static readonly string s_Session = Guid.NewGuid().ToString("N");
        static int s_Version;

        /// <summary>What each mesh key exports, filled by the last snapshot.</summary>
        static readonly Dictionary<string, (Mesh mesh, Material[] materials)> s_MeshSources = new();
        static readonly Dictionary<string, Task<string>> s_Exports = new();

        static string s_LastGesture;
        static int s_GestureUndoGroup;

        /// <summary>v2: textures live beside the meshes (see ExternalizeImages), not inside each GLB.</summary>
        static string MeshDirectory => Path.GetFullPath("Library/SceneSync/meshes-v2");
        static string TextureDirectory => Path.GetFullPath("Library/SceneSync/textures");

        static SceneSyncCommands()
        {
            ObjectChangeEvents.changesPublished += (ref ObjectChangeEventStream stream) =>
            {
                if (stream.length > 0) s_Version++;
            };
            Undo.undoRedoPerformed += () => s_Version++;
            EditorSceneManager.sceneOpened += (_, _) => s_Version++;
            EditorSceneManager.sceneClosed += _ => s_Version++;
            EditorSceneManager.sceneSaved += _ => s_Version++;
            EditorSceneManager.activeSceneChangedInEditMode += (_, _) => s_Version++;
        }

        [CliCommand("scene_sync_version", "Change counter for the open scenes; poll it and re-fetch scene_sync_snapshot when it moves.",
            MainThreadRequired = false, Tags = new[] { "scenes" })]
        static object Version() => new { session = s_Session, version = s_Version };

        [CliCommand("scene_sync_snapshot", "Hierarchy, local transforms, lights and environment of the open scenes, with a mesh key per renderer for scene_sync_mesh.",
            Tags = new[] { "scenes" })]
        static object Snapshot()
        {
            var scenes = new List<object>();
            var nodes = new List<object>();
            var context = new SnapshotContext();

            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                scenes.Add(new { name = scene.name, path = scene.path, isDirty = scene.isDirty, isActive = scene == SceneManager.GetActiveScene() });
                foreach (var root in scene.GetRootGameObjects())
                    Walk(root.transform, null, nodes, context);
            }

            return new { session = s_Session, version = s_Version, scenes, environment = Environment(), materials = context.MaterialTable, nodes };
        }

        [CliCommand("scene_sync_snapshot_file", "Write scene_sync_snapshot to Library/SceneSync/snapshot.json and return its path. For big scenes: the Pipeline server takes seconds to send a multi-MB result, a file read takes milliseconds.",
            Tags = new[] { "scenes" })]
        static object SnapshotFile()
        {
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(Snapshot());
            var path = Path.GetFullPath("Library/SceneSync/snapshot.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temp = path + ".partial";
            File.WriteAllText(temp, json);
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
            return new { path, bytes = json.Length, version = s_Version };
        }

        [CliCommand("scene_sync_mesh", "Export the mesh and materials behind a snapshot mesh key to a GLB under Library/SceneSync/meshes (cached per key).",
            Tags = new[] { "scenes", "assets" })]
        static async Task<object> ExportMesh([CliArg("key", "Mesh key from scene_sync_snapshot")] string key)
        {
            var path = Path.Combine(MeshDirectory, key + ".glb");
            if (File.Exists(path)) return new { key, path, cached = true };

            if (!s_MeshSources.ContainsKey(key)) Snapshot();
            if (!s_MeshSources.TryGetValue(key, out var source))
                throw new ArgumentException($"Unknown mesh key '{key}' — take a fresh scene_sync_snapshot.");

            // Several viewers may ask for the same mesh at once; export it once.
            if (!s_Exports.TryGetValue(key, out var export))
                s_Exports[key] = export = WriteGlb(source.mesh, source.materials, path);
            try
            {
                await export;
            }
            finally
            {
                s_Exports.Remove(key);
            }
            return new { key, path, cached = false };
        }

        [CliCommand("scene_sync_set_transform", "Set a GameObject's local transform (Unity space). Calls sharing a gesture id collapse into one Undo step.",
            Tags = new[] { "gameobjects" })]
        static object SetTransform(
            [CliArg("id", "GameObject id from scene_sync_snapshot")] string id,
            [CliArg("p", "Local position [x,y,z]")] float[] p = null,
            [CliArg("r", "Local rotation quaternion [x,y,z,w]")] float[] r = null,
            [CliArg("s", "Local scale [x,y,z]")] float[] s = null,
            [CliArg("gesture", "Id shared by every call of one drag")] string gesture = null,
            [CliArg("e", "Local rotation as Inspector Euler angles [x,y,z]; used instead of r")] float[] e = null)
        {
            if (Resolve(id) is not GameObject go)
                throw new ArgumentException($"No GameObject with id {id}");

            if (gesture == null || gesture != s_LastGesture)
            {
                Undo.IncrementCurrentGroup();
                Undo.SetCurrentGroupName($"Transform {go.name} from dashboard");
                s_GestureUndoGroup = Undo.GetCurrentGroup();
                s_LastGesture = gesture;
            }

            var t = go.transform;
            Undo.RecordObject(t, $"Transform {go.name} from dashboard");
            if (p is { Length: 3 }) t.localPosition = new Vector3(p[0], p[1], p[2]);
            if (r is { Length: 4 }) t.localRotation = new Quaternion(r[0], r[1], r[2], r[3]);
            if (e is { Length: 3 }) TransformUtils.SetInspectorRotation(t, new Vector3(e[0], e[1], e[2]));
            if (s is { Length: 3 }) t.localScale = new Vector3(s[0], s[1], s[2]);
            Undo.CollapseUndoOperations(s_GestureUndoGroup);

            return new { id, version = s_Version };
        }

        // ── Snapshot ────────────────────────────────────────────────────────────

        static void Walk(Transform t, string parent, List<object> nodes, SnapshotContext context)
        {
            var go = t.gameObject;
            if ((go.hideFlags & HideFlags.HideInHierarchy) != 0) return;

            var id = Id(go);
            nodes.Add(new
            {
                id,
                parent,
                name = go.name,
                active = go.activeSelf,
                p = V(t.localPosition),
                r = new[] { t.localRotation.x, t.localRotation.y, t.localRotation.z, t.localRotation.w },
                s = V(t.localScale),
                e = V(t.localEulerAngles),
                mesh = MeshKey(go, context, out var materialIds),
                materials = materialIds,
                light = LightData(go),
                camera = go.TryGetComponent(out Camera cam)
                    ? new { fov = cam.fieldOfView, near = cam.nearClipPlane, far = cam.farClipPlane, main = go.CompareTag("MainCamera"), clear = cam.clearFlags.ToString().ToLowerInvariant(), background = C(cam.backgroundColor) }
                    : null,
                virtualCamera = VirtualCamera(go),
            });

            foreach (Transform child in t) Walk(child, id, nodes, context);
        }

        /// <summary>
        /// Per-snapshot caches. Big scenes reuse a few hundred meshes and materials across tens of
        /// thousands of renderers, and the AssetDatabase lookups behind a signature are the slow part.
        /// </summary>
        sealed class SnapshotContext
        {
            public readonly Dictionary<Object, string> Signatures = new();
            public readonly Dictionary<string, string> Keys = new();
            public readonly Dictionary<Material, string> MaterialIds = new();
            /// <summary>Material id → live values, sent once per snapshot instead of once per renderer.</summary>
            public readonly Dictionary<string, object> MaterialTable = new();
        }

        static string MeshKey(GameObject go, SnapshotContext context, out string[] materialIds)
        {
            materialIds = null;
            if (!go.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null) return null;
            if (!go.TryGetComponent(out MeshRenderer renderer) || !renderer.enabled) return null;

            var mesh = filter.sharedMesh;
            var materials = renderer.sharedMaterials;
            materialIds = new string[materials.Length];
            var signature = new StringBuilder(Signature(context, mesh, () => AssetSignature(mesh)));
            for (var i = 0; i < materials.Length; i++)
            {
                var m = materials[i];
                signature.Append('|').Append(m == null ? "none" : Signature(context, m, () => MaterialSignature(m)));
                materialIds[i] = m == null ? null : MaterialId(context, m);
            }

            var text = signature.ToString();
            if (context.Keys.TryGetValue(text, out var key)) return key;

            using var sha = SHA1.Create();
            key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").Substring(0, 20).ToLowerInvariant();
            context.Keys[text] = key;
            s_MeshSources[key] = (mesh, materials);
            return key;
        }

        static string Signature(SnapshotContext context, Object asset, Func<string> compute)
        {
            if (!context.Signatures.TryGetValue(asset, out var signature))
                context.Signatures[asset] = signature = compute();
            return signature;
        }

        static string MaterialId(SnapshotContext context, Material m)
        {
            if (context.MaterialIds.TryGetValue(m, out var id)) return id;
            id = Id(m);
            context.MaterialIds[m] = id;
            context.MaterialTable[id] = MaterialValues(m);
            return id;
        }

        static string MaterialSignature(Material m)
        {
            var signature = new StringBuilder(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(m, out var guid, out long localId) ? $"{guid}:{localId}" : "scene:" + Id(m));
            signature.Append(':').Append(m.shader != null ? m.shader.name : "none");
            foreach (var name in m.GetTexturePropertyNames())
            {
                var texture = m.GetTexture(name);
                if (texture != null) signature.Append(':').Append(name).Append('=').Append(AssetSignature(texture));
            }
            return signature.ToString();
        }

        /// <summary>The material numbers the browser applies live, by material name (glTFast keeps names).</summary>
        static object MaterialValues(Material m)
        {
            var emissive = m.IsKeywordEnabled("_EMISSION") && m.HasProperty("_EmissionColor") ? m.GetColor("_EmissionColor") : Color.black;
            // Shader Graphs: report what their URP/Lit stand-in was exported with, or these would reset it.
            if (LitStandIns.TryDescribe(m, out var look))
                return new
                {
                    name = m.name,
                    color = new[] { look.Tint.r, look.Tint.g, look.Tint.b, look.Tint.a },
                    metallic = look.Metallic,
                    smoothness = look.Smoothness,
                    emission = C(emissive),
                };

            var color = m.HasProperty("_BaseColor") ? m.GetColor("_BaseColor") : m.HasProperty("_Color") ? m.GetColor("_Color") : Color.white;
            return new
            {
                name = m.name,
                color = new[] { color.r, color.g, color.b, color.a },
                metallic = m.HasProperty("_Metallic") ? m.GetFloat("_Metallic") : 0f,
                smoothness = m.HasProperty("_Smoothness") ? m.GetFloat("_Smoothness") : m.HasProperty("_Glossiness") ? m.GetFloat("_Glossiness") : 0.5f,
                emission = C(emissive),
            };
        }

        static string AssetSignature(Object asset) =>
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out var guid, out long localId)
                ? $"{guid}:{localId}:{EditorUtility.GetDirtyCount(asset)}"
                : "scene:" + Id(asset);

        /// <summary>
        /// A Cinemachine camera on this GameObject (CinemachineCamera, or the legacy CinemachineVirtualCamera):
        /// its lens, for the browser's camera picker. By reflection, so projects without Cinemachine compile.
        /// </summary>
        static object VirtualCamera(GameObject go)
        {
            foreach (var behaviour in go.GetComponents<Behaviour>())
            {
                if (behaviour == null) continue;
                var type = behaviour.GetType();
                if (type.Name != "CinemachineCamera" && type.Name != "CinemachineVirtualCamera") continue;
                var lens = type.GetField("Lens")?.GetValue(behaviour) ?? type.GetField("m_Lens")?.GetValue(behaviour);
                float Lens(string name, float fallback) =>
                    lens?.GetType().GetField(name)?.GetValue(lens) is float value ? value : fallback;
                return new
                {
                    fov = Lens("FieldOfView", 60f),
                    near = Lens("NearClipPlane", 0.1f),
                    far = Lens("FarClipPlane", 5000f),
                    enabled = behaviour.enabled,
                };
            }
            return null;
        }

        static object LightData(GameObject go)
        {
            if (!go.TryGetComponent(out Light light) || !light.enabled) return null;
            return new
            {
                type = light.type.ToString().ToLowerInvariant(),
                color = C(light.color),
                intensity = light.intensity,
                range = light.range,
                spotAngle = light.spotAngle,
                shadows = light.shadows != LightShadows.None,
                // Baked lights (and area lights, which are baked-only) add nothing at runtime: the browser skips them.
                mode = light.lightmapBakeType.ToString().ToLowerInvariant(),
            };
        }

        static object Environment()
        {
            var sky = RenderSettings.skybox;
            return new
            {
                ambientMode = RenderSettings.ambientMode.ToString().ToLowerInvariant(),
                ambientSky = C(RenderSettings.ambientSkyColor),
                ambientEquator = C(RenderSettings.ambientEquatorColor),
                ambientGround = C(RenderSettings.ambientGroundColor),
                ambientIntensity = RenderSettings.ambientIntensity,
                fog = RenderSettings.fog,
                fogColor = C(RenderSettings.fogColor),
                fogMode = RenderSettings.fogMode.ToString().ToLowerInvariant(),
                fogDensity = RenderSettings.fogDensity,
                fogStart = RenderSettings.fogStartDistance,
                fogEnd = RenderSettings.fogEndDistance,
                sun = RenderSettings.sun != null ? Id(RenderSettings.sun.gameObject) : null,
                skyTint = sky != null && sky.HasProperty("_SkyTint") ? C(sky.GetColor("_SkyTint")) : null,
                skyGround = sky != null && sky.HasProperty("_GroundColor") ? C(sky.GetColor("_GroundColor")) : null,
                skyExposure = sky != null && sky.HasProperty("_Exposure") ? sky.GetFloat("_Exposure") : 1f,
                skybox = SceneSyncLook.Sky(),
                post = SceneSyncLook.Post(),
            };
        }

        // ── Export ──────────────────────────────────────────────────────────────

        static async Task<string> WriteGlb(Mesh mesh, Material[] materials, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));

            // Write the mesh and materials straight into a glTF — no stand-in GameObject. Creating and
            // destroying one publishes scene change events, which moved the version, which made every
            // viewer re-fetch the snapshot, which queued more exports: a feedback loop on big scenes.
            var writer = new GltfWriter(new ExportSettings
            {
                Format = GltfFormat.Binary,
                ImageDestination = ImageDestination.MainBuffer,
                FileConflictResolution = FileConflictResolution.Overwrite,
            });
            var materialExport = MaterialExport.GetDefaultMaterialExport();
            var materialIds = new int[materials.Length];
            // Shader Graph materials export through URP/Lit stand-ins (same names), or they come out untextured.
            var standIns = materials.Select(LitStandIns.Create).ToArray();
            var temp = path + ".partial.glb";
            try
            {
                for (var i = 0; i < materials.Length; i++)
                    materialIds[i] = materials[i] != null && writer.AddMaterial(standIns[i] ?? materials[i], out var id, materialExport) ? id : -1;

                var node = writer.AddNode(name: mesh.name);
                writer.AddMeshToNode((int)node, mesh, materialIds, null);
                writer.AddScene(new[] { node }, mesh.name);

                // Write aside and move into place, so a reader never sees half a file.
                if (!await SaveSync(writer, temp))
                    throw new InvalidOperationException($"glTFast could not write '{mesh.name}'");
            }
            finally
            {
                foreach (var standIn in standIns)
                    if (standIn != null) Object.DestroyImmediate(standIn);
            }
            ExternalizeImages(temp);
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
            return path;
        }

        /// <summary>
        /// glTFast's synchronous save (what GameObjectExport's forceSync uses) is internal on GltfWriter.
        /// The public async one awaits Editor ticks outside Play Mode — once per texture it encodes — so a
        /// textured scene exported at under one mesh a second. Falls back to it if glTFast renames the method.
        /// </summary>
        static readonly System.Reflection.MethodInfo s_SaveSync = typeof(GltfWriter).GetMethod(
            "SaveToFileAndDisposeInternal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null, new[] { typeof(string), typeof(bool) }, null);

        static Task<bool> SaveSync(GltfWriter writer, string path) =>
            s_SaveSync != null
                ? Task.FromResult(((Task<bool>)s_SaveSync.Invoke(writer, new object[] { path, true })).GetAwaiter().GetResult())
                : writer.SaveToFileAndDispose(path);

        /// <summary>
        /// Moves every image embedded in a GLB out to Library/SceneSync/textures/&lt;content hash&gt;, and points
        /// the GLB at it (../textures/…, beside the meshes directory). glTFast embeds a full copy of each
        /// texture in every GLB that uses it — a texture shared by 200 meshes was stored, downloaded and
        /// uploaded 200 times. Named by content, so each image exists once and never changes.
        /// </summary>
        static void ExternalizeImages(string glbPath)
        {
            var glb = File.ReadAllBytes(glbPath);
            var jsonLength = BitConverter.ToInt32(glb, 12);
            var json = Newtonsoft.Json.Linq.JObject.Parse(Encoding.UTF8.GetString(glb, 20, jsonLength));
            if (json["images"] is not Newtonsoft.Json.Linq.JArray images || images.Count == 0) return;

            var binStart = 20 + jsonLength + 8;
            var views = (Newtonsoft.Json.Linq.JArray)json["bufferViews"];
            var moved = new HashSet<int>();
            Directory.CreateDirectory(TextureDirectory);

            foreach (var image in images)
            {
                if (image["bufferView"] == null) continue;
                var viewIndex = image.Value<int>("bufferView");
                var view = views[viewIndex];
                var bytes = new byte[view.Value<int>("byteLength")];
                Buffer.BlockCopy(glb, binStart + (view.Value<int?>("byteOffset") ?? 0), bytes, 0, bytes.Length);

                using var sha = SHA1.Create();
                var hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").Substring(0, 24).ToLowerInvariant();
                var extension = image.Value<string>("mimeType") == "image/jpeg" ? "jpg" : "png";
                var file = Path.Combine(TextureDirectory, $"{hash}.{extension}");
                if (!File.Exists(file)) File.WriteAllBytes(file, bytes);

                ((Newtonsoft.Json.Linq.JObject)image).Remove("bufferView");
                image["uri"] = $"../textures/{hash}.{extension}";
                moved.Add(viewIndex);
            }

            // Rebuild the binary chunk without the moved views, and renumber the views that remain.
            var remap = new Dictionary<int, int>();
            var keptViews = new Newtonsoft.Json.Linq.JArray();
            using var bin = new MemoryStream();
            for (var i = 0; i < views.Count; i++)
            {
                if (moved.Contains(i)) continue;
                var view = (Newtonsoft.Json.Linq.JObject)views[i];
                while (bin.Length % 4 != 0) bin.WriteByte(0);
                var offset = (int)bin.Length;
                bin.Write(glb, binStart + (view.Value<int?>("byteOffset") ?? 0), view.Value<int>("byteLength"));
                view["byteOffset"] = offset;
                remap[i] = keptViews.Count;
                keptViews.Add(view);
            }
            while (bin.Length % 4 != 0) bin.WriteByte(0);
            json["bufferViews"] = keptViews;
            json["buffers"][0]["byteLength"] = bin.Length;
            foreach (var token in json.Descendants().OfType<Newtonsoft.Json.Linq.JProperty>().Where(p => p.Name == "bufferView").ToList())
                token.Value = remap[(int)token.Value];

            var jsonBytes = Encoding.UTF8.GetBytes(json.ToString(Newtonsoft.Json.Formatting.None));
            var jsonPadded = (jsonBytes.Length + 3) & ~3;
            var binBytes = bin.ToArray();
            using var output = new BinaryWriter(File.Create(glbPath));
            output.Write(0x46546C67);  // "glTF"
            output.Write(2);
            output.Write(12 + 8 + jsonPadded + 8 + binBytes.Length);
            output.Write(jsonPadded);
            output.Write(0x4E4F534A);  // "JSON"
            output.Write(jsonBytes);
            for (var i = jsonBytes.Length; i < jsonPadded; i++) output.Write((byte)' ');
            output.Write(binBytes.Length);
            output.Write(0x004E4942);  // "BIN\0"
            output.Write(binBytes);
        }

        // ── Helpers ─────────────────────────────────────────────────────────────

#if UNITY_6000_5_OR_NEWER
        internal static string Id(Object obj) => EntityId.ToULong(obj.GetEntityId()).ToString();

        internal static Object Resolve(string id) =>
            ulong.TryParse(id, out var value) ? EditorUtility.EntityIdToObject(EntityId.FromULong(value)) : null;
#else
        // Unity 6000.3 has no EntityId.ToULong/FromULong: fall back to instance ids, still sent as strings.
        internal static string Id(Object obj) => obj.GetInstanceID().ToString();

        internal static Object Resolve(string id) =>
            int.TryParse(id, out var value) ? EditorUtility.InstanceIDToObject(value) : null;
#endif

        static float[] V(Vector3 v) => new[] { v.x, v.y, v.z };

        static float[] C(Color c) => new[] { c.r, c.g, c.b };
    }
}
