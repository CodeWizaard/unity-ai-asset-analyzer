using System;
using System.IO;
using System.Collections.Generic;
using UnityEditor;

namespace CodeWizaard.AssetAnalyzer
{
    internal enum Stage { Checking, Render, Metadata, Cached, Missing, Caption, Indexed, Error, Skipped, Unknown }

    internal sealed class QueuePlan
    {
        internal sealed class Item
        {
            internal string id, path, name;
            internal bool repeat, changedModel;
            internal Stage stage;
        }

        internal Item[] items = Array.Empty<Item>();
        internal int revision, scanned;
        internal int Repeats { get; private set; }
        internal int ModelChanges { get; private set; }
        readonly int[] counts = new int[Enum.GetValues(typeof(Stage)).Length];
        QueueState queue;
        int previous;
        internal int Count(Stage stage) => counts[(int)stage];

        internal static Stage Classify(Entry row, QueueState job, bool passed, bool skipped,
            string path, string hash, bool visual)
        {
            if (skipped) return Stage.Skipped;
            if (string.IsNullOrEmpty(path)) return Stage.Missing;
            if (passed)
            {
                if (row == null) return Stage.Unknown;
                if (!string.IsNullOrEmpty(row.error)) return Stage.Error;
                return row.HasCaption ? Stage.Caption : Stage.Indexed;
            }
            if (Catalog.Reuse(row, path, hash, job, visual)) return Stage.Cached;
            return job.ai && visual ? Stage.Render : Stage.Metadata;
        }

        internal void Reset(QueueState job)
        {
            queue = job;
            items = new Item[job.ids.Length];
            scanned = 0;
            Repeats = ModelChanges = 0;
            previous = job.cursor;
            Array.Clear(counts, 0, counts.Length);
            revision++;
        }

        // Resolve paths and dependency hashes in short slices. Indexer checks them again at execution.
        internal void Tick(Indexer worker)
        {
            if (worker.Loading) return;
            if (queue != worker.job) Reset(worker.job);
            int before = scanned;
            double end = EditorApplication.timeSinceStartup + .003;
            while (scanned < items.Length && scanned - before < 64)
            {
                Inspect(scanned++, worker.rows);
                if (EditorApplication.timeSinceStartup >= end) break;
            }
            if (before != scanned) revision++;
            while (previous < queue.cursor)
            {
                if (previous < before) Inspect(previous, worker.rows);
                previous++;
                revision++;
            }
        }

        void Inspect(int index, Dictionary<string,Entry> rows)
        {
            if (items[index] != null)
            {
                counts[(int)items[index].stage]--;
                if (items[index].repeat) Repeats--;
                if (items[index].changedModel) ModelChanges--;
            }
            var item = items[index] = new Item { id = queue.ids[index] };
            try
            {
                string path = AssetDatabase.GUIDToAssetPath(item.id);
                if (!path.StartsWith("Assets/", StringComparison.Ordinal) || !File.Exists(path)) path = "";
                item.path = path;
                item.name = path.Length == 0 ? item.id : Path.GetFileName(path);
                rows.TryGetValue(item.id, out var row);
                bool pending = index >= queue.cursor && path.Length != 0;
                bool visual = pending && queue.ai && Catalog.Visual(AssetDatabase.GetMainAssetTypeAtPath(path));
                string hash = pending && row != null && !queue.force ? Catalog.Hash(path) : null;
                item.stage = Classify(row, queue, index < queue.cursor, queue.skipped.Contains(item.id), path, hash, visual);
                if (item.stage == Stage.Render && row != null && row.HasCaption)
                {
                    item.repeat = true;
                    Repeats++;
                    if (row.model != queue.model)
                    {
                        item.changedModel = true;
                        ModelChanges++;
                    }
                }
            }
            catch (Exception)
            {
                item.name = item.id;
                item.stage = Stage.Unknown;
            }
            counts[(int)item.stage]++;
        }
    }
}
