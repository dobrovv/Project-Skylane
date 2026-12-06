using UnityEngine;
[ExecuteInEditMode]
public class DrawNormals : MonoBehaviour
{
    public float normalLength = 0.2f;
    public Color normalColor = Color.cyan;
    [ExecuteInEditMode]
    private void OnDrawGizmosSelected()
    {
        MeshFilter meshFilter = GetComponent<MeshFilter>();
        if (meshFilter == null || meshFilter.sharedMesh == null) return;

        Mesh mesh = meshFilter.sharedMesh;
        Vector3[] vertices = mesh.vertices;
        Vector3[] normals = mesh.normals;

        Gizmos.color = normalColor;
        for (int i = 0; i < vertices.Length; i++)
        {
            Vector3 worldPos = transform.TransformPoint(vertices[i]);
            Vector3 worldNormal = transform.TransformDirection(normals[i]);
            Gizmos.DrawLine(worldPos, worldPos + worldNormal * normalLength);
        }
    }
}