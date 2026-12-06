using System.Collections.Generic;
using System.Linq;
using Unity.VisualScripting;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

[ExecuteInEditMode]
[RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
public class TunnelGen : MonoBehaviour
{


    public const int   LaneCount = 16;
    public const float TunnelRadius = 1.0f;
    public const float LaneAngle = Mathf.PI * 2f / LaneCount;

    public struct TMesh
    {
        public List<Vector3> vs;
        public List<int>     ts;
        public List<Vector2> uvs;
        public List<Vector3> ns;
    }

    private void GenQuad(TMesh m, Vector3 a, Vector3 b, Vector3 c, Vector3 d,
                     Vector3 na, Vector3 nb, Vector3 nc, Vector3 nd)
    {
        int tsc = m.vs.Count;

        m.vs.AddRange(new[] { a, b, c, d });
        m.ns.AddRange(new[] { na, nb, nc, nd });
        m.ts.AddRange(new[] { tsc + 0, tsc + 2, tsc + 1, tsc + 0, tsc + 3, tsc + 2 });
        m.uvs.AddRange(new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) });
    }

    // Radius at distance z along the tunnel. The tunnel is not a perfect cylinder, it pulsates and pinches.
    public static float RadiusAt(float z)
    {
        float wave = Mathf.Sin(z * 1.2f) * 0.35f;          // пульсация: амплитуда 0.35, период ~5.2 ед
        float pinch = (Mathf.PingPong(z, 2f) - 1f) * 0.25f; // щипок 0..2 ед туда-обратно
        return Mathf.Max(0.3f, TunnelRadius + wave + pinch);  // нижняя граница: радиус не схлопывается в 0
    }

    // Derivative of the radius at z (central difference, works for any RadiusAt)
    static float RadiusSlopeAt(float z)
    {
        const float h = 0.01f;
        return (RadiusAt(z + h) - RadiusAt(z - h)) / (2f * h);
    }

    static Vector3 InwardNormal(Vector3 radialDir, float slope)
    {
        // radialDir = (cosθ, sinθ, 0); inward normal tilts toward +z when the tunnel widens
        return new Vector3(-radialDir.x, -radialDir.y, slope).normalized;
    }


    // How "open" the cross-section is at distance d: 1 = full tunnel, 0 = flat road.
    public const float RoadStart = 20f;   // tunnel is closed before this distance
    public const float RoadLength = 30f;   // distance over which it unrolls

    static float OpenAt(float d)
    {
        float t = (d - RoadStart) / RoadLength;   // 0..1 across the transition
        return Mathf.SmoothStep(1f, 0f, t);       // smooth ease, clamped outside 0..1
    }

    // Position of lane k at distance d.
    private static Vector3 Position(float k, float d)
    {
        float R = TunnelRadius;
        float open = OpenAt(d);

        // Distance along the cross-section, measured from the bottom point.
        // It does not depend on 'open', so the surface unrolls instead of stretching.
        float phi = (k - LaneCount * 0.5f) * LaneAngle;
        float arcLength = R * phi;

        // Curvature of the cross-section: 1/R for a circle, 0 for a straight line.
        float curvature = open / R;

        // Direction the surface is heading at this point.
        float heading = curvature * arcLength;   // same as open * phi

        float x, y;
        if (curvature < 1e-4f)
        {
            // Flat road. Avoids dividing by zero.
            x = arcLength;
            y = -R;
        }
        else
        {
            // Circular arc of radius 1/curvature, resting on the road line y = -R.
            x = Mathf.Sin(heading) / curvature;
            y = -R + (1f - Mathf.Cos(heading)) / curvature;
        }

        return new Vector3(x, y, d);
    }

    private void Surface(float k, float d, out Vector3 pos, out Vector3 normal)
    {
        pos = Position(k, d);

        // Normal = cross product of the two surface directions (inward).
        const float e = 1e-1f;
        Vector3 alongTunnel = Position(k, d + e) - Position(k, d - e);
        Vector3 acrossRing = Position(k + e, d) - Position(k - e, d);
        normal = Vector3.Cross(alongTunnel, acrossRing).normalized;
        Debug.Log("normal: " + normal);
    }

    private void GenRing2(TMesh m, float distance)
    {
        float zc = distance;
        float zf = distance + 1f;
        for (int i = 0; i < LaneCount; i++)
        {
            int next = i + 1;   // no wrap-around, see note above

            Surface(i, zc, out Vector3 closer0, out Vector3 normal0);
            Surface(next, zc, out Vector3 closer1, out Vector3 normal1);
            Surface(next, zf, out Vector3 farder0, out Vector3 normal2);
            Surface(i, zf, out Vector3 farder1, out Vector3 normal3);

            GenQuad(m, closer0, closer1, farder0, farder1,
                na: normal0, nb: normal1, nc: normal2, nd: normal3);
        }
    }

    [ExecuteInEditMode]
    void Start()
    {
        Mesh mesh = new Mesh();
        mesh.name = "MyMesh";


        TMesh m = new TMesh();
        m.vs = new List<Vector3>();
        m.ts = new List<int>();
        m.uvs = new List<Vector2>();
        m.ns = new List<Vector3>();

        for (int i = 0; i < 100; i++)
            GenRing2(m,i);

        mesh.vertices = m.vs.ToArray();
        mesh.triangles = m.ts.ToArray();
        mesh.uv = m.uvs.ToArray();

        mesh.normals = m.ns.ToArray();
        mesh.RecalculateBounds();

        GetComponent<MeshFilter>().mesh = mesh;
        GetComponent<MeshRenderer>().material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
    }
}