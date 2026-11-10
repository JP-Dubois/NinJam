using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace JpPipelineTest.ScenePreview
{
    /// <summary>
    /// Scene-view style navigation for the preview camera: left drag orbits, right or middle
    /// drag pans, the wheel zooms. Idle until the first input, so whatever drives the camera
    /// (Cinemachine, a saved pose) sets the opening shot; then it takes over from that pose.
    /// InteractionEnded tells when the user lets go, so the pose can be saved and restored.
    /// </summary>
    public class OrbitCamera : MonoBehaviour
    {
        const float OrbitSpeed = 0.25f;  // degrees per pixel
        const float ZoomStep = 0.1f;     // share of the distance per wheel notch
        const float WheelRestTime = 0.25f;  // seconds without a wheel tick that end a zoom

        /// <summary>Called once when the user takes over: stop whatever else drives the camera.</summary>
        public Action TakingOver;

        /// <summary>
        /// Called once per interaction that moved the camera, when it ends: every mouse button is up,
        /// and the wheel has rested for WheelRestTime.
        /// </summary>
        public Action InteractionEnded;

        bool m_Active;
        Vector3 m_Pivot;
        float m_Distance;
        float m_Yaw, m_Pitch;
        // The current interaction has moved the camera, and InteractionEnded is still to come.
        bool m_Moved;
        float m_LastWheelTime = float.NegativeInfinity;

        /// <summary>The user is mid-interaction: a drag or zoom has moved the camera and not ended yet.</summary>
        public bool Interacting => m_Moved;

        /// <summary>Hand the camera back: the next input takes over again from the pose it has then.</summary>
        public void Release()
        {
            m_Active = false;
            m_Moved = false;
        }

        /// <summary>
        /// Take over from the pose the camera has now, orbiting <paramref name="pivot"/> at <paramref name="distance"/>
        /// (a pose restored as it was saved): the next drag continues from there. TakingOver is not called.
        /// </summary>
        public void Resume(Vector3 pivot, float distance)
        {
            m_Pivot = pivot;
            m_Distance = distance;
            SetAnglesFromView();
            m_Moved = false;
            m_Active = true;
        }

        /// <summary>What the camera orbits: its own pivot once it has taken over, else the one the next drag would pick.</summary>
        public (Vector3 pivot, float distance) CurrentPivot() => m_Active ? (m_Pivot, m_Distance) : FindPivot();

        void TakeOver()
        {
            TakingOver?.Invoke();
            (m_Pivot, m_Distance) = FindPivot();
            SetAnglesFromView();
            m_Active = true;
        }

        /// <summary>
        /// Orbit around what the camera looks at: the first collider its centre ray hits, else the
        /// nearest rendered geometry (many scenes have no colliders where the camera looks).
        /// </summary>
        (Vector3 pivot, float distance) FindPivot()
        {
            var distance = Physics.Raycast(transform.position, transform.forward, out var hit, MaxPivotDistance)
                ? hit.distance
                : RenderedPivotDistance();
            return (transform.position + transform.forward * distance, distance);
        }

        void SetAnglesFromView()
        {
            // From the view direction, not eulerAngles: a pose set by Cinemachine can come back as
            // (180 - pitch, yaw + 180, 180), which would flip the view upside down on the first drag.
            var forward = transform.forward;
            m_Yaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
            m_Pitch = Mathf.Clamp(-Mathf.Asin(Mathf.Clamp(forward.y, -1f, 1f)) * Mathf.Rad2Deg, -89f, 89f);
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
            var pressed = mouse.leftButton.isPressed || mouse.rightButton.isPressed || mouse.middleButton.isPressed;
            var dragging = delta != Vector2.zero && pressed;
            if (!dragging && scroll == 0)
            {
                // One end per interaction, however many drags and wheel ticks it took.
                if (m_Moved && !pressed && Time.unscaledTime - m_LastWheelTime >= WheelRestTime)
                {
                    m_Moved = false;
                    InteractionEnded?.Invoke();
                }
                return;
            }
            if (!m_Active) TakeOver();
            m_Moved = true;
            if (scroll != 0) m_LastWheelTime = Time.unscaledTime;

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
