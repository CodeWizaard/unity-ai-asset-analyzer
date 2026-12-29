using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace CodeWizaard.AssetAnalyzer
{
    // Draw assets directly. Never instantiate prefabs or run their behaviours.
    internal static class AssetImages
    {
        sealed class Part
        {
            public Mesh mesh;
            public Material[] materials;
            public Matrix4x4 transform;
        }

        internal static List<byte[]> Capture(Entry entry, int size, int count)
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(entry.path);
            if (!asset) throw new InvalidDataException("Asset unavailable");
            if (asset is Texture2D texture)
            {
                float scale = (float)size / Mathf.Max(texture.width, texture.height);
                int w = Mathf.Max(32, Mathf.RoundToInt(texture.width * scale));
                int h = Mathf.Max(32, Mathf.RoundToInt(texture.height * scale));
                return new List<byte[]> { Jpeg(texture, w, h) };
            }

            var parts = new List<Part>();
            void Add(Mesh mesh, Matrix4x4 matrix, Material[] materials)
            {
                if (mesh && mesh.vertexCount > 0) parts.Add(new Part { mesh = mesh, transform = matrix, materials = materials });
            }
            if (asset is GameObject go)
            {
                var omit = new HashSet<Renderer>();
                foreach (var group in go.GetComponentsInChildren<LODGroup>(true))
                    foreach (var lod in group.GetLODs().Skip(1))
                        foreach (var renderer in lod.renderers) omit.Add(renderer);
                foreach (var renderer in go.GetComponentsInChildren<Renderer>(true))
                {
                    if (omit.Contains(renderer) || !renderer.enabled) continue;
                    if (renderer is SkinnedMeshRenderer skin) Add(skin.sharedMesh, skin.localToWorldMatrix, skin.sharedMaterials);
                    else if (renderer is MeshRenderer && renderer.TryGetComponent(out MeshFilter filter))
                        Add(filter.sharedMesh, renderer.localToWorldMatrix, renderer.sharedMaterials);
                }
            }
            else if (asset is Mesh mesh) Add(mesh, Matrix4x4.identity, Array.Empty<Material>());
            else if (asset is Material material)
            {
                Add(Resources.GetBuiltinResource<Mesh>("Sphere.fbx"), Matrix4x4.identity, new[]{material});
                count = 1;
            }
            if (parts.Count == 0) throw new InvalidDataException("No supported mesh for a preview");

            var points = new List<Vector3>(parts.Count * 8);
            foreach (var part in parts)
            {
                Bounds b = part.mesh.bounds;
                for (int i = 0; i < 8; i++)
                    points.Add(part.transform.MultiplyPoint3x4(new Vector3(
                        (i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z)));
            }
            var bounds = new Bounds(points[0], Vector3.zero);
            foreach (var v in points) bounds.Encapsulate(v);
            float radius = Mathf.Max(.001f, bounds.extents.magnitude);
            if (!float.IsFinite(radius)) throw new InvalidDataException("Invalid mesh bounds");
            entry.details += $", bounds: {bounds.size:F2}";
            var utility = new PreviewRenderUtility();
            var images = new List<byte[]>();
            try
            {
                var cam = utility.camera;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(.32f,.35f,.38f,1);
                cam.orthographic = true;
                cam.nearClipPlane = Mathf.Max(.0001f, radius * .02f);
                cam.farClipPlane = radius * 6f;
                cam.allowHDR = false;
                cam.allowMSAA = false;
                utility.ambientColor = new Color(.45f,.45f,.45f);
                void Draw()
                {
                    foreach (var part in parts)
                        for (int sub = 0; sub < part.mesh.subMeshCount; sub++)
                        {
                            Material mat = sub < part.materials.Length ? part.materials[sub] : null;
                            if (!mat) mat = GraphicsSettings.currentRenderPipeline?.defaultMaterial ?? AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
                            utility.DrawMesh(part.mesh, part.transform, mat, sub);
                        }
                    utility.Render(true);
                }
                for (int i = 0; i < count; i++)
                {
                    Quaternion rotation = Quaternion.Euler(22, -32 + i * (360f / count), 0);
                    var inverse = Quaternion.Inverse(rotation);
                    float extent = .001f;
                    foreach (var v in points)
                    {
                        var local = inverse * (v - bounds.center);
                        extent = Mathf.Max(extent, Mathf.Max(Mathf.Abs(local.x), Mathf.Abs(local.y)));
                    }
                    cam.orthographicSize = 1.09f * extent;
                    cam.transform.SetPositionAndRotation(bounds.center - (rotation * Vector3.forward) * radius * 3f, rotation);
                    utility.lights[0].intensity = 1.35f;
                    utility.lights[0].transform.rotation = rotation * Quaternion.Euler(32, 35, 0);
                    utility.lights[1].intensity = .85f;
                    utility.lights[1].transform.rotation = rotation * Quaternion.Euler(-15, -52, 0);
                    utility.BeginPreview(new Rect(0,0,size,size), GUIStyle.none);
                    Texture rendered;
                    try
                    {
                        Draw();
                    }
                    finally { rendered = utility.EndPreview(); }
                    var frame = Jpeg(rendered, size, size, true);
                    if (frame == null)
                    {
                        utility.BeginPreview(new Rect(0,0,size,size), GUIStyle.none);
                        try { Draw(); }
                        finally { rendered = utility.EndPreview(); }
                        frame = Jpeg(rendered, size, size, true);
                    }
                    if (frame == null) throw new InvalidDataException("Empty 3D preview. Check materials and geometry.");
                    images.Add(frame);
                }
            }
            finally { utility.Cleanup(); }
            return images;
        }

        static byte[] Jpeg(Texture source, int width, int height, bool rejectBlank = false)
        {
            if (!source) throw new InvalidDataException("Preview unavailable");
            var previous = RenderTexture.active;
            var target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            Texture2D cpu = null;
            try
            {
                Graphics.Blit(source, target);
                RenderTexture.active = target;
                cpu = new Texture2D(width, height, TextureFormat.RGB24, false);
                cpu.ReadPixels(new Rect(0,0,width,height),0,0,false);
                cpu.Apply(false);
                if (rejectBlank)
                {
                    var rgb = cpu.GetRawTextureData<byte>();
                    bool changed = false;
                    for (int p = 3; p < rgb.Length; p += 3)
                        if (rgb[p] != rgb[0] || rgb[p+1] != rgb[1] || rgb[p+2] != rgb[2]) { changed = true; break; }
                    if (!changed) return null;
                }
                return cpu.EncodeToJPG(90);
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
                if (cpu) Object.DestroyImmediate(cpu);
            }
        }
    }
}
