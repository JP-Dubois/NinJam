using System;
using System.Collections;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;

namespace JpPipelineTest.ScenePreview
{
    /// <summary>
    /// The UP Dashboard's Scene Preview, rendered by Unity itself: a Web player that
    /// loads a scene from an AssetBundle built by ScenePreviewBuild (scene_preview_bundle).
    ///
    /// The page drives it with <c>unityInstance.SendMessage("ScenePreview", "Load", url)</c>
    /// and hears back through ScenePreview_Report (Plugins/WebGL/ScenePreview.jslib), as a
    /// <c>scene-preview</c> window event: ready, downloading, loading, loaded or error.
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

            var camera = Camera.main;
            if (!camera)
            {
                camera = new GameObject("Preview Camera").AddComponent<Camera>();
                camera.transform.SetPositionAndRotation(new Vector3(0, 10, -20), Quaternion.Euler(25, 0, 0));
            }
            // The pose saved in the scene, before Cinemachine or gameplay scripts move the camera.
            m_Camera = camera;
            m_SavedPose = (camera.transform.position, camera.transform.rotation);
            m_Orbit = camera.GetComponent<OrbitCamera>() ?? camera.gameObject.AddComponent<OrbitCamera>();
            // Whatever drives the camera would fight the orbit controls once the user takes over.
            m_Orbit.TakingOver = () => SetDrivers(false);
            ApplyCameraMode();

            Send("loaded", SceneManager.GetActiveScene().name, 1);
        }

        Camera m_Camera;
        OrbitCamera m_Orbit;
        (Vector3 position, Quaternion rotation) m_SavedPose;
        bool m_SavedCamera;

        /// <summary>
        /// Called from JS. "game": the camera's own scripts (Cinemachine, …) frame the shot, as in
        /// the Editor's Game view. "saved": the camera's transform as saved in the scene. Either way
        /// the first drag hands the camera to the orbit controls.
        /// </summary>
        public void SetCameraMode(string mode)
        {
            m_SavedCamera = mode == "saved";
            ApplyCameraMode();
        }

        void ApplyCameraMode()
        {
            if (!m_Camera) return;
            m_Orbit.Release();
            SetDrivers(!m_SavedCamera);
            if (m_SavedCamera) m_Camera.transform.SetPositionAndRotation(m_SavedPose.position, m_SavedPose.rotation);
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
