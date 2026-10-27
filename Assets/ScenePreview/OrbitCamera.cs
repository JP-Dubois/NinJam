using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace JpPipelineTest.ScenePreview
{
    /// <summary>
    /// Scene-view style navigation for the preview camera: left drag orbits, right or middle
    /// drag pans, the wheel zooms. Idle until the first input, so whatever drives the camera
    /// (Cinemachine, a saved pose) sets the opening shot; then it takes over from that pose.
    /// </summary>
    public class OrbitCamera : MonoBehaviour
    {
        const float OrbitSpeed = 0.25f;  // degrees per pixel
        const float ZoomStep = 0.1f;     // share of the distance per wheel notch

        /// <summary>Called once when the user takes over: stop whatever else drives the camera.</summary>
        public Action TakingOver;

        bool m_Active;
        Vector3 m_Pivot;
        float m_Distance;
        float m_Yaw, m_Pitch;

        /// <summary>Hand the camera back: the next input takes over again from the pose it has then.</summary>
        public void Release() => m_Active = false;

        void TakeOver()
        {
            TakingOver?.Invoke();
            // Orbit around what the camera looks at: the first collider its centre ray hits, else the
            // nearest rendered geometry (many scenes have no colliders where the camera looks).
            m_Distance = Physics.Raycast(transform.position, transform.forward, out var hit, MaxPivotDistance)
                ? hit.distance
                : RenderedPivotDistance();
            m_Pivot = transform.position + transform.forward * m_Distance;
            // From the view direction, not eulerAngles: a pose set by Cinemachine can come back as
            // (180 - pitch, yaw + 180, 180), which would flip the view upside down on the first drag.
            var forward = transform.forward;
            m_Yaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
            m_Pitch = Mathf.Clamp(-Mathf.Asin(Mathf.Clamp(forward.y, -1f, 1f)) * Mathf.Rad2Deg, -89f, 89f);
            m_Active = true;
        }

        const float MaxPivotDistance = 500f;
        const float FallbackPivotDistance = 20f;
        const float MinPivotDistance = 0.5f;

        /// <summary>
        /// Distance to the nearest visible renderer the centre ray crosses, by bounding box. Boxes around
        /// the camera itself (a room or a whole building it stands in) are skipped: they would pin the
        /// pivot to the lens. With nothing on the ray, the nearest geometry in front of the camera.
        /// </summary>
        float RenderedPivotDistance()
        {
            var ray = new Ray(transform.position, transform.forward);
            var onRay = float.MaxValue;
            var ahead = float.MaxValue;
            foreach (var renderer in FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (!renderer.enabled || !renderer.isVisible || renderer is ParticleSystemRenderer) continue;
                var bounds = renderer.bounds;
                if (bounds.Contains(ray.origin)) continue;
                if (bounds.IntersectRay(ray, out var distance) && distance >= MinPivotDistance)
                    onRay = Mathf.Min(onRay, distance);
                // Depth of the box's nearest point along the view, for the fallback.
                var depth = Vector3.Dot(bounds.ClosestPoint(ray.origin) - ray.origin, ray.direction);
                if (depth >= MinPivotDistance) ahead = Mathf.Min(ahead, depth);
            }
            if (onRay < MaxPivotDistance) return onRay;
            return ahead < MaxPivotDistance ? ahead : FallbackPivotDistance;
        }

        void LateUpdate()
        {
            var mouse = Mouse.current;
            if (mouse == null) return;
            var delta = mouse.delta.ReadValue();
            var scroll = mouse.scroll.ReadValue().y;
            var dragging = delta != Vector2.zero && (mouse.leftButton.isPressed || mouse.rightButton.isPressed || mouse.middleButton.isPressed);
            if (!dragging && scroll == 0) return;
            if (!m_Active) TakeOver();

            if (mouse.leftButton.isPressed && delta != Vector2.zero)
            {
                m_Yaw += delta.x * OrbitSpeed;
                m_Pitch = Mathf.Clamp(m_Pitch - delta.y * OrbitSpeed, -89f, 89f);
            }
            else if ((mouse.rightButton.isPressed || mouse.middleButton.isPressed) && delta != Vector2.zero)
            {
                // Pan so the point under the cursor follows it, whatever the distance.
                var scale = m_Distance * 2f * Mathf.Tan(GetComponent<Camera>().fieldOfView * 0.5f * Mathf.Deg2Rad) / Screen.height;
                m_Pivot -= (transform.right * delta.x + transform.up * delta.y) * scale;
            }

            if (scroll != 0)
                m_Distance = Mathf.Clamp(m_Distance * (1f - Mathf.Sign(scroll) * ZoomStep), 0.1f, 5000f);

            var rotation = Quaternion.Euler(m_Pitch, m_Yaw, 0);
            transform.SetPositionAndRotation(m_Pivot - rotation * Vector3.forward * m_Distance, rotation);
        }
    }
}
