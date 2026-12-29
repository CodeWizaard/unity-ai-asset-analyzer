using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace CodeWizaard.AssetAnalyzer
{
    internal enum Scope { Prefabs, Visual, All, Selection }
    internal enum Workload { Quiet, Balanced, Fast, Custom }

    [Serializable]
    internal sealed class Settings
    {
        public Scope scope;
        public Workload profile;
        public int port = 1234, batch = 10, duty = 20, resolution = 384, views = 1;
        public int temperature = 75, busy = 60, minFree = 800, device;
        public bool watchGpu, ai, english;
        public string model = "qwen/qwen3.5-9b";

        internal void Preset(Workload value)
        {
            profile = value;
            switch (value)
            {
                case Workload.Quiet:    duty = 20; resolution = 384; views = 1; busy = 60; break;
                case Workload.Balanced: duty = 50; resolution = 512; views = 2; busy = 80; break;
                case Workload.Fast:     duty = 90; resolution = 768; views = 2; busy = 95; break;
            }
        }

        internal double Rest(double seconds) =>
            Math.Max(0.1, seconds * (100.0 / Math.Max(1, duty) - 1.0));
    }

    [Serializable]
    internal sealed class Caption
    {
        public string title = "", description = "", category = "", usage = "";
        public string[] tags = Array.Empty<string>();
    }

    [Serializable]
    internal sealed class Entry
    {
        public string guid, path, hash, type, details, model, language, error;
        public long bytes, triangles;
        public int views, pixels;
        public Caption caption;
        public bool HasCaption => caption != null && !string.IsNullOrWhiteSpace(caption.description);
        internal bool Matches(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return true;
            var text = path + " " + type + " " + details + " " + caption?.title + " " + caption?.category
                + " " + caption?.description + " " + caption?.usage + " " + string.Join(" ", caption?.tags ?? Array.Empty<string>());
            return query.Split(new[]{' '}, StringSplitOptions.RemoveEmptyEntries)
                .All(word => text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }

    [Serializable]
    internal sealed class QueueState
    {
        public string[] ids = Array.Empty<string>();
        [NonSerialized] internal HashSet<string> skipped = new HashSet<string>();
        public string generation;
        public int cursor;
        public bool ai, english, force;
        public string model;
        public Scope scope;
        public int Remaining => ids.Length - cursor;
    }

    [Serializable]
    internal sealed class Checkpoint
    {
        public string generation;
        public int cursor;
        public string[] skipped;
    }

    // The full GUID list is written once. Never apply the previous cursor to a new queue.
    internal sealed class JobStore
    {
        readonly string queue, progress;
        internal JobStore(string directory)
        {
            queue = Path.Combine(directory, "queue.json");
            progress = Path.Combine(directory, "progress.json");
        }

        internal QueueState Load()
        {
            var job = Disk.Read<QueueState>(queue) ?? new QueueState();
            var saved = Disk.Read<Checkpoint>(progress);
            job.skipped = new HashSet<string>();
            if (saved != null && saved.generation == job.generation && !string.IsNullOrEmpty(job.generation))
            {
                job.cursor = saved.cursor;
                if (saved.skipped != null) job.skipped.UnionWith(saved.skipped);
            }
            if (job.ids == null || job.cursor < 0 || job.cursor > job.ids.Length) throw new InvalidDataException(queue);
            return job;
        }

        internal void Save(QueueState job)
        {
            job.generation = Guid.NewGuid().ToString("N");
            Disk.Save(queue, job);
        }

        internal void Advance(QueueState job)
        {
            if (string.IsNullOrEmpty(job.generation)) Save(job);
            Disk.Save(progress, new Checkpoint { generation = job.generation, cursor = job.cursor + 1, skipped = job.skipped.ToArray() });
            job.cursor++;
        }
    }

    [Serializable]
    internal sealed class ExportData
    {
        public Entry[] assets;
    }

    internal static class Disk
    {
        internal static readonly string Root = Path.GetFullPath("UserSettings/AIAssetAnalyzer");
        internal static string Record(string id) => Path.Combine(Root, "records", ValidId(id) + ".json");
        internal static string Thumb(string id) => Path.Combine(Root, "thumbs", ValidId(id) + ".jpg");
        internal static bool HasThumb(string id) => Guid.TryParseExact(id, "N", out _) && File.Exists(Thumb(id));
        static string ValidId(string id) => Guid.TryParseExact(id, "N", out _) ? id : throw new InvalidDataException("Invalid GUID");

        internal static T Read<T>(string file) where T : class
        {
            if (!File.Exists(file)) return null;
            try { return JsonUtility.FromJson<T>(File.ReadAllText(file)); }
            catch (ArgumentException) { throw new InvalidDataException("Invalid JSON in " + file); }
        }

        internal static void Save(string file, object data) => Write(file, Encoding.UTF8.GetBytes(JsonUtility.ToJson(data)));

        internal static void Write(string file, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string temp = file + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            if (File.Exists(file)) File.Replace(temp, file, null);
            else File.Move(temp, file);
        }
    }

    internal static class Catalog
    {
        internal static bool Visual(Type t) => t != null && (typeof(GameObject).IsAssignableFrom(t)
            || typeof(Texture2D).IsAssignableFrom(t) || t == typeof(Material) || t == typeof(Mesh));

        internal static string[] Discover(Scope scope)
        {
            var paths = scope == Scope.Selection
                ? Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath)
                : AssetDatabase.GetAllAssetPaths().AsEnumerable();
            return paths.Where(p => p.StartsWith("Assets/", StringComparison.Ordinal) && !AssetDatabase.IsValidFolder(p))
                .Where(p => scope != Scope.Prefabs || p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                .Where(p => scope != Scope.Visual || Visual(AssetDatabase.GetMainAssetTypeAtPath(p)))
                .OrderBy(p => p, StringComparer.Ordinal).Select(p => AssetDatabase.AssetPathToGUID(p))
                .Where(id => id.Length == 32).Distinct().ToArray();
        }

        internal static string Hash(string path) => AssetDatabase.GetAssetDependencyHash(path).ToString();

        internal static bool Reuse(Entry row, string path, string hash, QueueState queue, bool visual)
        {
            if (row == null || queue.force || row.hash != hash || row.path != path || !string.IsNullOrEmpty(row.error)) return false;
            return !queue.ai || !visual || (row.HasCaption && row.model == queue.model && row.language == (queue.english ? "en" : "ru"));
        }

        internal static Entry Inspect(string id, string path, string hash, Type type)
        {
            var row = new Entry { guid = id, path = path, hash = hash, type = type?.Name ?? Path.GetExtension(path),
                bytes = new FileInfo(path).Length, details = "" };
            if (type == typeof(GameObject))
            {
                var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (!go) throw new InvalidDataException("Missing GameObject");
                var parts = go.GetComponentsInChildren<Renderer>(true);
                var meshes = go.GetComponentsInChildren<MeshFilter>(true).Select(f => f.sharedMesh)
                    .Concat(go.GetComponentsInChildren<SkinnedMeshRenderer>(true).Select(r => r.sharedMesh)).Where(m => m).ToList();
                row.triangles = meshes.Sum(Triangles);
                var materials = parts.SelectMany(r => r.sharedMaterials).Where(m => m).Select(m => m.name).Distinct().Take(14);
                row.details = $"Meshes: {meshes.Count}, triangles: {row.triangles}, materials: {string.Join(", ", materials)}";
            }
            else if (type == typeof(Mesh))
            {
                var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
                row.triangles = Triangles(mesh);
                row.details = $"Vertices: {mesh.vertexCount}, triangles: {row.triangles}, bounds: {mesh.bounds.size:F2}";
            }
            else if (type == typeof(Texture2D))
            {
                var image = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                row.details = $"{image.width} × {image.height}, {image.format}";
            }
            else if (type == typeof(Material))
            {
                var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                row.details = "Shader: " + mat.shader.name;
            }
            else if (type == typeof(AudioClip))
            {
                var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(path);
                row.details = $"{clip.length:F2} s, {clip.frequency} Hz, channels: {clip.channels}";
            }
            else if (type == typeof(AnimationClip))
            {
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
                row.details = $"{clip.length:F2} s, {clip.frameRate:F1} fps";
            }
            else row.details = $"Dependencies: {AssetDatabase.GetDependencies(path, false).Length}";
            return row;
        }

        static long Triangles(Mesh mesh)
        {
            long sum = 0;
            for (int i = 0; i < mesh.subMeshCount; i++)
                if (mesh.GetTopology(i) == MeshTopology.Triangles) sum += mesh.GetIndexCount(i) / 3;
            return sum;
        }
    }
}
