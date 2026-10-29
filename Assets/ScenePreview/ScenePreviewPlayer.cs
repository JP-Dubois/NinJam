using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;

namespace JpPipelineTest.ScenePreview
{
    /// <summary>
    /// The UP Dashboard's Scene Preview, rendered by Unity itself: a Web player that
    /// loads a scene from an AssetBundle built by ScenePreviewBuild (scene_preview_bundle).
    ///
    /// The page drives it with <c>unityInstance.SendMessage("ScenePreview", "Load", url)</c>
    /// and hears back through ScenePreview_Report (Plugins/WebGL/ScenePreview.jslib), as a
    /// <c>scene-preview</c> window event: ready, downloading, loading, cameras, loaded or error.
    /// SetCamera picks the shot: see there.
    /// </summary>
    public class ScenePreviewPlayer : MonoBehaviour
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] static extern void ScenePreview_Report(string json);
#else
        static void ScenePreview_Report(string json) => Debug.Log($"[ScenePreview] {json}");
#endif

        [Serializable]
        struct Report { public string status; public string detail; public float progress; }

        AssetBundle m_Bundle;

        void Awake()
        {
            name = "ScenePreview";
            DontDestroyOnLoad(gameObject);
#if UNITY_WEBGL && !UNITY_EDITOR
            // The player lives inside the dashboard: leave the keyboard to its search fields.
            WebGLInput.captureAllKeyboardInput = false;
#endif
        }

        void Start() => Send("ready");

        // The preview has no player control: it must never hide or lock the cursor. In WebGL a locked cursor is a
        // browser pointer lock on the canvas, and the cursor disappears over the whole dashboard until Esc.
        void LateUpdate()
        {
            if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
            if (!Cursor.visible) Cursor.visible = true;
        }

        /// <summary>
        /// Starter Assets-style input scripts (FirstPersonInputs, StarterAssetsInputs…) lock the cursor on focus
        /// through a public <c>cursorLocked</c> field: turn it off in whatever the scene brings.
        /// </summary>
        static void ReleaseCursorLockers()
        {
            foreach (var behaviour in FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                var field = behaviour.GetType().GetField("cursorLocked");
                if (field != null && field.FieldType == typeof(bool)) field.SetValue(behaviour, false);
            }
        }

        /// <summary>Loads the scene in the AssetBundle at <paramref name="url"/>, replacing the shown one.</summary>
        public void Load(string url)
        {
            StopAllCoroutines();
            StartCoroutine(LoadScene(url));
        }

        IEnumerator LoadScene(string url)
        {
            AssetBundle bundle;
            using (var request = UnityWebRequestAssetBundle.GetAssetBundle(url))
            {
                var download = request.SendWebRequest();
                while (!download.isDone)
                {
                    Send("downloading", url, request.downloadProgress);
                    yield return null;
                }
                if (request.result != UnityWebRequest.Result.Success)
                {
                    Send("error", $"Downloading the scene failed: {request.error}");
                    yield break;
                }
                bundle = DownloadHandlerAssetBundle.GetContent(request);
            }

            var scenes = bundle.GetAllScenePaths();
            if (scenes.Length == 0)
            {
                bundle.Unload(true);
                Send("error", "The bundle holds no scene");
                yield break;
            }

            var load = SceneManager.LoadSceneAsync(scenes[0], LoadSceneMode.Single);
            while (!load.isDone)
            {
                Send("loading", scenes[0], load.progress);
                yield return null;
            }
            // The previous scene is gone with LoadSceneMode.Single: its bundle can go too.
            if (m_Bundle) m_Bundle.Unload(true);
            m_Bundle = bundle;
            // So is any swapped-in object, and the object it stood in for.
            m_SwapTarget = null;
            m_Swapped = null;

            var camera = Camera.main;
            if (!camera)
            {
                camera = new GameObject("Preview Camera").AddComponent<Camera>();
                camera.transform.SetPositionAndRotation(new Vector3(0, 10, -20), Quaternion.Euler(25, 0, 0));
            }
            // The pose saved in the scene, before Cinemachine or gameplay scripts move the camera.
            m_Camera = camera;
            m_SavedPose = (camera.transform.position, camera.transform.rotation);
            m_SavedFieldOfView = camera.fieldOfView;
            m_BrainBlends = null;
            m_Orbit = camera.GetComponent<OrbitCamera>() ?? camera.gameObject.AddComponent<OrbitCamera>();
            // Whatever drives the camera would fight the orbit controls once the user takes over.
            m_Orbit.TakingOver = () => SetDrivers(false);
            FindCinemachine();
            ApplyCamera();

            Send("cameras", JsonUtility.ToJson(new CameraList { names = m_VirtualCameras.ConvertAll(c => c.name).ToArray() }));
            ReleaseCursorLockers();
            Send("loaded", SceneManager.GetActiveScene().name, 1);
        }

        [Serializable] struct CameraList { public string[] names; }

        Camera m_Camera;
        OrbitCamera m_Orbit;
        (Vector3 position, Quaternion rotation) m_SavedPose;
        // Captured at load; with a CinemachineBrain it can already be the live camera's lens.
        float m_SavedFieldOfView;
        const float ViewpointFieldOfView = 60f;
        // The brain's authored blends, kept while picks cut straight to their camera.
        (object defaultBlend, object customBlends)? m_BrainBlends;
        string m_CameraId = "game";
        // By type name, so this compiles in projects without Cinemachine.
        readonly List<Behaviour> m_VirtualCameras = new();
        readonly List<bool> m_VirtualCamerasEnabled = new();
        // Timelines with a Cinemachine track: they cut between cameras and would override a pick.
        readonly List<PlayableDirector> m_CameraTimelines = new();

        void FindCinemachine()
        {
            m_VirtualCameras.Clear();
            m_VirtualCamerasEnabled.Clear();
            m_CameraTimelines.Clear();
            foreach (var behaviour in FindObjectsByType<Behaviour>(FindObjectsSortMode.InstanceID))
            {
                var type = behaviour.GetType().Name;
                if (type != "CinemachineCamera" && type != "CinemachineVirtualCamera") continue;
                m_VirtualCameras.Add(behaviour);
                m_VirtualCamerasEnabled.Add(behaviour.enabled);
            }
            foreach (var director in FindObjectsByType<PlayableDirector>(FindObjectsSortMode.None))
            {
                if (director.playableAsset == null) continue;
                foreach (var output in director.playableAsset.outputs)
                    if (output.outputTargetType != null && output.outputTargetType.Name == "CinemachineBrain")
                    {
                        m_CameraTimelines.Add(director);
                        break;
                    }
            }
        }

        /// <summary>
        /// Called from JS: which camera frames the shot. The first drag then hands it to the orbit controls.
        ///   "game"                 Cinemachine and its timelines as authored, as in the Editor's Game view
        ///   "saved"                the camera's transform as saved in the scene
        ///   "cm:&lt;index&gt;"           one Cinemachine camera from the "cameras" report, made the live one
        ///   "look:&lt;object&gt;|x,y,z"  a fixed view of the named object, from that world-space offset
        /// </summary>
        public void SetCamera(string id)
        {
            m_CameraId = id;
            ApplyCamera();
        }

        /// <summary>The earlier name of SetCamera, for pages that only know "game" and "saved".</summary>
        public void SetCameraMode(string mode) => SetCamera(mode);

        void ApplyCamera()
        {
            if (!m_Camera) return;
            m_Orbit.Release();
            var id = m_CameraId ?? "game";
            var pick = id.StartsWith("cm:") && int.TryParse(id.Substring(3), out var index) && index >= 0 && index < m_VirtualCameras.Count ? index : -1;

            // Cinemachine cameras: all as authored, or only the picked one live.
            for (var i = 0; i < m_VirtualCameras.Count; i++)
                if (m_VirtualCameras[i]) m_VirtualCameras[i].enabled = pick < 0 ? m_VirtualCamerasEnabled[i] : i == pick;
            foreach (var director in m_CameraTimelines)
            {
                if (!director) continue;
                if (pick >= 0) director.Stop();
                else if (director.state != PlayState.Playing && director.playOnAwake) director.Play();
            }

            if (id == "game" || pick >= 0)
            {
                // A pick cuts straight to its camera; the game view keeps the scene's own blends.
                SetBrainCuts(pick >= 0);
                SetDrivers(true);
                return;
            }

            SetDrivers(false);
            if (id.StartsWith("look:") && TryLookAt(id.Substring(5), out var pose))
            {
                // A fixed overview: a standard lens, not whatever (often telephoto) lens Cinemachine left behind.
                m_Camera.fieldOfView = ViewpointFieldOfView;
                m_Camera.transform.SetPositionAndRotation(pose.position, pose.rotation);
            }
            else
            {
                m_Camera.fieldOfView = m_SavedFieldOfView;
                m_Camera.transform.SetPositionAndRotation(m_SavedPose.position, m_SavedPose.rotation);
            }
        }

        /// <summary>"&lt;object name&gt;|x,y,z": stand at the object's centre plus that offset, looking at the centre.</summary>
        bool TryLookAt(string spec, out (Vector3 position, Quaternion rotation) pose)
        {
            pose = default;
            var parts = spec.Split('|');
            // The placeholder is hidden (inactive: GameObject.Find skips it): frame what stands on it, or its spot.
            var target = m_SwapTarget && NameIn(m_SwapTarget.name, parts[0]) ? (m_Swapped ? m_Swapped : m_SwapTarget) : FindFirst(parts[0]);
            if (!target) return false;
            var offset = new Vector3(0, 4, -4);
            if (parts.Length > 1)
            {
                var xyz = parts[1].Split(',');
                if (xyz.Length == 3 &&
                    float.TryParse(xyz[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                    float.TryParse(xyz[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                    float.TryParse(xyz[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                    offset = new Vector3(x, y, z);
            }
            var centre = target.transform.position;
            if (RenderedBounds(target) is Bounds bounds)
            {
                centre = bounds.center;
                // A swapped-in asset can be much smaller than what the view was framed for (a 30 cm lantern
                // for a 1 m cube): come closer along the same direction, so it fills a good part of the frame.
                if (target == m_Swapped)
                    offset = offset.normalized * Mathf.Clamp(bounds.size.magnitude * 2.2f, 1.2f, offset.magnitude);
            }
            var position = centre + offset;
            pose = (position, Quaternion.LookRotation(centre - position, Vector3.up));
            return true;
        }

        // ── Swap: show another asset where a scene object stands (preview only) ──

        readonly Dictionary<string, AssetBundle> m_AssetBundles = new();
        GameObject m_SwapTarget;
        GameObject m_Swapped;

        /// <summary>
        /// Called from JS: "&lt;object name&gt;|&lt;asset bundle url&gt;[|&lt;shared shader bundle url&gt;]". Loads the
        /// asset from its own bundle (scene_preview_asset_bundle) — after the shared shader bundle it depends on,
        /// once — places it where the object stands (its rotation, resting on its base, at the asset's own 1:1
        /// scale) and hides the object. Another Swap replaces it again.
        /// </summary>
        public void Swap(string spec)
        {
            var parts = spec.Split('|');
            if (parts.Length < 2) return;
            StartCoroutine(SwapRoutine(parts[0], parts[1], parts.Length > 2 ? parts[2] : null));
        }

        /// <summary>Called from JS: take the placed asset away (the placeholder stays hidden).</summary>
        public void RestoreSwap()
        {
            if (m_Swapped) Destroy(m_Swapped);
            m_Swapped = null;
            ReframeLookAt();
            Send("swapped", "");
        }

        /// <summary>
        /// Called from JS with "Name[,OtherName…]": the scene's placeholder, which only marks where a selected asset
        /// goes. Hidden from then on; the first name found wins (older saves can use another name).
        /// </summary>
        public void HidePlaceholder(string names)
        {
            if (!m_SwapTarget || !NameIn(m_SwapTarget.name, names)) m_SwapTarget = FindFirst(names);
            if (m_SwapTarget) m_SwapTarget.SetActive(false);
        }

        static bool NameIn(string name, string names) => Array.IndexOf(names.Split(','), name) >= 0;

        static GameObject FindFirst(string names)
        {
            foreach (var name in names.Split(','))
                if (GameObject.Find(name) is GameObject found) return found;
            return null;
        }

        /// <summary>In a look-at view, frame what now stands there (the swapped-in asset, or the original again).</summary>
        void ReframeLookAt()
        {
            if (m_CameraId != null && m_CameraId.StartsWith("look:")) ApplyCamera();
        }

        IEnumerator LoadBundle(string url, Action<AssetBundle> done)
        {
            if (m_AssetBundles.TryGetValue(url, out var cached) && cached)
            {
                done(cached);
                yield break;
            }
            using var request = UnityWebRequestAssetBundle.GetAssetBundle(url);
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success)
            {
                Send("swap-error", $"Loading the asset failed: {request.error}");
                done(null);
                yield break;
            }
            var bundle = DownloadHandlerAssetBundle.GetContent(request);
            m_AssetBundles[url] = bundle;
            done(bundle);
        }

        IEnumerator SwapRoutine(string targetName, string url, string sharedUrl)
        {
            if (!m_SwapTarget || !NameIn(m_SwapTarget.name, targetName))
            {
                if (m_SwapTarget) RestoreSwap();
                m_SwapTarget = FindFirst(targetName);
            }
            if (!m_SwapTarget)
            {
                Send("swap-error", $"There is no {targetName} in this scene");
                yield break;
            }

            Send("swapping", url);
            // The shared shaders first: the asset's materials point into that bundle.
            if (!string.IsNullOrEmpty(sharedUrl))
            {
                AssetBundle shared = null;
                yield return LoadBundle(sharedUrl, b => shared = b);
                if (!shared) yield break;
            }
            AssetBundle bundle = null;
            yield return LoadBundle(url, b => bundle = b);
            if (!bundle) yield break;
            // The bundle's main asset: for a model file, its root GameObject.
            var names = bundle.GetAllAssetNames();
            var load = names.Length > 0 ? bundle.LoadAssetAsync<GameObject>(names[0]) : null;
            if (load != null) yield return load;
            var prefab = load?.asset as GameObject;
            if (!prefab)
            {
                Send("swap-error", "That asset has nothing to place");
                yield break;
            }

            // Its footprint (a hidden placeholder has no rendered bounds: its transform then), then the asset on it.
            var anchor = m_SwapTarget.transform;
            var footprint = RenderedBounds(m_SwapTarget) ?? new Bounds(anchor.position, anchor.lossyScale);
            if (m_Swapped) Destroy(m_Swapped);
            m_Swapped = Instantiate(prefab, anchor.position, anchor.rotation);
            m_Swapped.name = prefab.name + " (preview)";
            if (RenderedBounds(m_Swapped) is Bounds placed)
                m_Swapped.transform.position += new Vector3(
                    footprint.center.x - placed.center.x, footprint.min.y - placed.min.y, footprint.center.z - placed.center.z);
            m_SwapTarget.SetActive(false);
            ReframeLookAt();
            Send("swapped", prefab.name);
        }

        static Bounds? RenderedBounds(GameObject root)
        {
            Bounds? bounds = null;
            foreach (var r in root.GetComponentsInChildren<Renderer>())
            {
                if (r is ParticleSystemRenderer) continue;
                if (bounds is Bounds b) { b.Encapsulate(r.bounds); bounds = b; }
                else bounds = r.bounds;
            }
            return bounds;
        }

        /// <summary>
        /// Make the CinemachineBrain cut instead of blending (scenes often author multi-second blends,
        /// which feel broken in a picker), or restore its blends. By reflection, like the rest.
        /// </summary>
        void SetBrainCuts(bool cut)
        {
            Behaviour brain = null;
            foreach (var b in m_Camera.GetComponents<Behaviour>())
                if (b.GetType().Name == "CinemachineBrain") brain = b;
            if (!brain) return;
            var type = brain.GetType();
            var defaultBlend = type.GetField("DefaultBlend") ?? type.GetField("m_DefaultBlend");
            var customBlends = type.GetField("CustomBlends") ?? type.GetField("m_CustomBlends");
            if (m_BrainBlends == null) m_BrainBlends = (defaultBlend?.GetValue(brain), customBlends?.GetValue(brain));

            if (!cut)
            {
                if (defaultBlend != null) defaultBlend.SetValue(brain, m_BrainBlends.Value.defaultBlend);
                if (customBlends != null) customBlends.SetValue(brain, m_BrainBlends.Value.customBlends);
                return;
            }
            if (defaultBlend != null)
            {
                // A boxed copy of the CinemachineBlendDefinition struct: Style = Cut (0), Time = 0.
                var blend = defaultBlend.GetValue(brain);
                var blendType = blend.GetType();
                var style = blendType.GetField("Style") ?? blendType.GetField("m_Style");
                style?.SetValue(blend, Enum.ToObject(style.FieldType, 0));
                (blendType.GetField("Time") ?? blendType.GetField("m_Time"))?.SetValue(blend, 0f);
                defaultBlend.SetValue(brain, blend);
            }
            customBlends?.SetValue(brain, null);
        }

        /// <summary>The camera's scripts other than Unity's own and the orbit controls: Cinemachine, gameplay.</summary>
        void SetDrivers(bool enabled)
        {
            foreach (var behaviour in m_Camera.GetComponents<MonoBehaviour>())
                if (!(behaviour is OrbitCamera) && behaviour.GetType().Namespace?.StartsWith("UnityEngine") != true)
                    behaviour.enabled = enabled;
        }

        static void Send(string status, string detail = "", float progress = 0) =>
            ScenePreview_Report(JsonUtility.ToJson(new Report { status = status, detail = detail, progress = progress }));
    }
}
