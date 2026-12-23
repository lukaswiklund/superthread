using ColossalFramework;
using UnityEngine;

namespace Superthread.Rendering
{
    // What the workers need to know about the frame's camera and world, read on the main thread.
    internal unsafe struct View
    {
        public Vector3 Position;
        public Vector3 Forward;
        public Vector3 Min;
        public Vector3 Max;
        public Vector3 ShadowOffset;
        public float Height;
        public float MinRenderDistance;
        public float ReferenceTimer;
        public float SimulationTimer;
        public float DayLight;
        public int LayerMask;
        public int UndergroundMask;

        // No info view is open.
        public bool Normal;

        // Normal and distance of the six sides of what the camera sees.
        public fixed float Planes[24];

        public View(RenderManager.CameraInfo camera)
        {
            Position = camera.m_position;
            Forward = camera.m_forward;
            Min = camera.m_bounds.min;
            Max = camera.m_bounds.max;
            ShadowOffset = camera.m_shadowOffset;
            Height = camera.m_height;
            MinRenderDistance = RenderManager.LevelOfDetailFactor * 5000f;
            ReferenceTimer = Singleton<SimulationManager>.instance.m_referenceTimer;
            SimulationTimer = Singleton<SimulationManager>.instance.m_simulationTimer;
            DayLight = Singleton<RenderManager>.instance.lightSystem.DayLightIntensity;
            LayerMask = camera.m_layerMask;
            UndergroundMask = 1 << Singleton<VehicleManager>.instance.m_undergroundLayer;
            Normal = Singleton<InfoManager>.instance.CurrentMode == InfoManager.InfoMode.None;
            fixed (float* planes = Planes)
            {
                SetPlane(planes, camera.m_planeA);
                SetPlane(planes + 4, camera.m_planeB);
                SetPlane(planes + 8, camera.m_planeC);
                SetPlane(planes + 12, camera.m_planeD);
                SetPlane(planes + 16, camera.m_planeE);
                SetPlane(planes + 20, camera.m_planeF);
            }
        }

        private static void SetPlane(float* target, Plane plane)
        {
            var normal = plane.normal;
            target[0] = normal.x;
            target[1] = normal.y;
            target[2] = normal.z;
            target[3] = plane.distance;
        }

        // CameraInfo.CheckRenderDistance
        public bool InRange(ref Vector3 point, float maxDistance)
        {
            float ahead = maxDistance * 0.45f;
            float x = point.x - Position.x - Forward.x * ahead;
            float y = point.y - Position.y - Forward.y * ahead;
            float z = point.z - Position.z - Forward.z * ahead;
            return x * x + y * y + z * z < maxDistance * maxDistance * 0.3025f;
        }

        // CameraInfo.Intersect
        public bool Intersects(ref Vector3 point, float radius)
        {
            var low = new Vector3(point.x - radius, point.y - radius, point.z - radius);
            var high = new Vector3(point.x + radius, point.y + radius, point.z + radius);
            if (ShadowOffset.x > 0f) high.x += ShadowOffset.x;
            else low.x += ShadowOffset.x;
            if (ShadowOffset.y > 0f) high.y += ShadowOffset.y;
            else low.y += ShadowOffset.y;
            if (ShadowOffset.z > 0f) high.z += ShadowOffset.z;
            else low.z += ShadowOffset.z;
            if (low.x > Max.x || high.x < Min.x || low.y > Max.y || high.y < Min.y || low.z > Max.z || high.z < Min.z) return false;

            fixed (float* planes = Planes)
            {
                for (float* plane = planes; plane < planes + 24; plane += 4)
                {
                    if (plane[3] + plane[0] * (plane[0] < 0f ? low.x : high.x) + plane[1] * (plane[1] < 0f ? low.y : high.y) +
                        plane[2] * (plane[2] < 0f ? low.z : high.z) < 0f) return false;
                }
            }
            return true;
        }

        public static void Extend(ref Vector3 min, ref Vector3 max, ref Vector3 point)
        {
            if (point.x < min.x) min.x = point.x;
            if (point.y < min.y) min.y = point.y;
            if (point.z < min.z) min.z = point.z;
            if (point.x > max.x) max.x = point.x;
            if (point.y > max.y) max.y = point.y;
            if (point.z > max.z) max.z = point.z;
        }
    }
}
