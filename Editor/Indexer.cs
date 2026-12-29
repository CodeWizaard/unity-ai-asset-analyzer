using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodeWizaard.AssetAnalyzer
{
    internal sealed class Indexer : IDisposable
    {
        static readonly JobStore Jobs = new JobStore(Disk.Root);
        static readonly string ConfigFile = Path.Combine(Disk.Root, "settings.json");
        internal readonly GpuMonitor gpu = new GpuMonitor();
        internal readonly Settings config;
        internal readonly Dictionary<string, Entry> rows = new Dictionary<string, Entry>();
        internal QueueState job { get; private set; }
        internal bool Running { get; private set; }
        internal bool Connecting => request != null && pending == null;
        internal string status = "";
        internal string token = "";
        internal string[] models = Array.Empty<string>();
        internal int revision;
        internal bool Analyzing => request != null && pending != null;
        internal bool WaitingForMemory { get; private set; }
        internal bool Interrupted { get; private set; }
        double retryGpu;
        internal int BatchLeft => left;
        internal string reportError = "";
        bool reportDirty = true;
        double reportDue;
        byte[] preview;

        internal void RefreshReport()
        {
            if (Loading) return;
            try
            {
                var described = CatalogExport.Sorted(rows.Values.Where(r => r.HasCaption));
                CatalogExport.Save(CatalogExport.LiveFile, ReportFormat.Txt, described, config.english);
                reportError = "";
            }
            catch (Exception ex) { reportError = ex.GetBaseException().Message; }
            reportDirty = false;
            reportDue = Now + 2;
        }
        internal int Errors => rows.Values.Count(e => !string.IsNullOrEmpty(e.error));

        readonly Queue<string> reading = new Queue<string>();
        internal bool Loading => reading.Count != 0;
        int left;
        double next, started;
        string activePath;
        Entry pending;
        Task<string> request;
        CancellationTokenSource cancellation;
        bool fetching;

        internal Indexer()
        {
            config = Disk.Read<Settings>(ConfigFile);
            if (config == null)
            {
                gpu.Poll(0, Now);
                config = new Settings { watchGpu = gpu.Available };
            }
            job = Jobs.Load();
            var folder = Path.Combine(Disk.Root, "records");
            if (Directory.Exists(folder))
                foreach (var file in Directory.EnumerateFiles(folder, "*.json")) reading.Enqueue(file);
            status = job.Remaining > 0
                ? (job.cursor == 0 ? L("Queue saved. Press Start.", "Очередь сохранена. Нажмите «Начать».")
                    : L("Paused. Press Resume to continue from the saved position.", "На паузе. Нажмите «Продолжить», чтобы начать с сохранённого места."))
                : L("Ready", "Готово к работе");
        }

        static double Now => EditorApplication.timeSinceStartup;
        internal string L(string en, string ru) => config.english ? en : ru;
        internal void SaveConfig() => Disk.Save(ConfigFile, config);

        internal void Prepare(string[] ids, bool force)
        {
            if (Running || Connecting || Loading) throw new InvalidOperationException("Busy");
            if (ids.Length == 0) { status = L("No matching assets", "Нет подходящих ресурсов"); return; }
            if (config.ai && string.IsNullOrWhiteSpace(config.model)) throw new InvalidOperationException("Select a model");
            var snapshot = new QueueState { ids = ids, ai = config.ai, scope = config.scope, model = config.model.Trim(),
                english = config.english, force = force };
            Jobs.Save(snapshot);
            job = snapshot;
            Interrupted = false;
            status = L("Queue saved", "Очередь сохранена");
        }

        internal void Resume()
        {
            if (Loading || Running || Connecting || job.Remaining <= 0) return;
            SaveConfig();
            left = config.batch > 0 ? config.batch : int.MaxValue;
            Running = true;
            Interrupted = false;
            status = L("Starting", "Запуск");
        }

        internal void Pause(string reason = null, bool warning = false)
        {
            Running = false;
            WaitingForMemory = false;
            retryGpu = 0;
            preview = null;
            if (reportDirty && !Loading) RefreshReport();
            if (request != null)
            {
                cancellation.Cancel();
                // Observe a possible transport fault even when the editor closes.
                request.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                next = Now + 3;
                ClearRequest();
            }
            pending = null;
            status = reason ?? L("Paused", "На паузе");
            Interrupted = warning;
            if (warning) Debug.LogWarning("[AI Asset Analyzer] " + reason);
        }

        internal void Fail(Exception ex)
        {
            string reason = ex.GetBaseException() is OperationCanceledException
                ? L("LM Studio timed out. Try fewer views or a smaller resolution.",
                    "LM Studio не ответила вовремя. Уменьшите число ракурсов или разрешение.")
                : ex.GetBaseException().Message;
            Pause(reason, true);
        }

        void ClearRequest()
        {
            cancellation?.Dispose();
            cancellation = null;
            request = null;
            fetching = false;
        }

        internal void Connect()
        {
            if (Running || request != null) return;
            Interrupted = false;
            cancellation = new CancellationTokenSource();
            request = LocalModel.List(config.port, token, cancellation.Token);
            fetching = true;
            status = L("Checking LM Studio…", "Проверка LM Studio…");
        }

        internal void Tick()
        {
            try
            {
                if (Loading)
                {
                    for (int i = 0; i < 32 && Loading; i++)
                    {
                        var file = reading.Dequeue();
                        var row = Disk.Read<Entry>(file);
                        if (row != null && row.guid == Path.GetFileNameWithoutExtension(file) && Guid.TryParseExact(row.guid, "N", out _))
                        {
                            var current = AssetDatabase.GUIDToAssetPath(row.guid);
                            if (current.StartsWith("Assets/", StringComparison.Ordinal)) rows[row.guid] = row;
                        }
                    }
                    revision++;
                    return;
                }
                if (reportDirty && Now >= reportDue) RefreshReport();
                if (fetching) { if (request.IsCompleted) Receive(); return; }
                if (!Running) return;
                if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling ||
                    BuildPipeline.isBuildingPlayer)
                {
                    Pause(L("Editor busy. Resume after compilation, build or Play mode.",
                        "Очередь на паузе. Нажмите «Продолжить» после компиляции, сборки или выхода из Play Mode."), true);
                    return;
                }
                if (request != null && !request.IsCompleted && config.watchGpu && job.ai)
                {
                    gpu.Poll(config.device, Now);
                    if (!gpu.Available) { Pause(L("NVML unavailable. Check GPU settings.", "Нет данных NVML. Проверьте настройки GPU."), true); return; }
                    if (gpu.Hot(config.temperature))
                    {
                        Pause(L("Temperature limit. Request cancelled.", "Порог температуры. Запрос отменён."), true);
                        return;
                    }
                }
                // An ordinary asset refresh must not cancel an in-flight prediction.
                if (EditorApplication.isUpdating)
                {
                    status = L("Waiting for asset import…", "Ждём окончания импорта ресурсов…");
                    return;
                }
                if (request != null && request.IsCompleted) { Receive(); return; }
                if (Now < next)
                {
                    status = L("Rest", "Перерыв") + $" · {Math.Ceiling(next-Now)} s";
                    return;
                }
                if (request == null)
                {
                    if (Now >= retryGpu)
                    {
                        WaitingForMemory = false;
                        Process();
                    }
                }
                else status = L($"Previews ready · {pending.views} × {pending.pixels} px · Waiting for LM Studio · {Now-started:F0} s",
                    $"Рендер готов · {pending.views} × {pending.pixels} px · Ждём ответ LM Studio · {Now-started:F0} с");
            }
            catch (Exception ex) { Fail(ex); }
        }

        // Check only jobs that actually render. Cached and metadata-only items can proceed.
        bool CanRender()
        {
            if (!config.watchGpu) return true;
            gpu.Poll(config.device, Now);
            if (!gpu.Available)
            {
                Pause(L("NVML unavailable. Check GPU settings.", "Нет данных NVML. Проверьте настройки GPU."), true);
                return false;
            }
            if (gpu.Hot(config.temperature))
                status = L("Cooling down","Ожидание охлаждения") + $" · {gpu.Temperature} °C → {config.temperature-5} °C";
            else if (gpu.Free < config.minFree)
            {
                WaitingForMemory = true;
                status = L($"Low VRAM. Free {gpu.Free} MiB, need {config.minFree} MiB.",
                    $"Мало видеопамяти. Свободно {gpu.Free} МиБ, требуется {config.minFree} МиБ.");
            }
            else if (gpu.Load >= config.busy)
                status = L("Waiting for GPU load below ", "Ждём снижения загрузки GPU ниже ") + config.busy + "%";
            else return true;
            retryGpu = Now + 1;
            return false;
        }

        void Process()
        {
            string id = job.ids[job.cursor];
            activePath = AssetDatabase.GUIDToAssetPath(id);
            if (!activePath.StartsWith("Assets/", StringComparison.Ordinal) || !File.Exists(activePath))
            {
                if (rows.Remove(id)) { revision++; reportDirty = true; }
                Advance(false);
                return;
            }
            started = Now;
            var type = AssetDatabase.GetMainAssetTypeAtPath(activePath);
            bool visual = Catalog.Visual(type);
            string hash = Catalog.Hash(activePath);
            rows.TryGetValue(id, out var previous);
            if (Catalog.Reuse(previous, activePath, hash, job, visual)) { Advance(false); return; }

            bool analyze = job.ai && visual;
            if (analyze && !CanRender()) return;
            try
            {
                pending = Catalog.Inspect(id, activePath, hash, type);
                if (analyze)
                {
                    var images = AssetImages.Capture(pending, config.resolution, config.views);
                    pending.views = images.Count;
                    pending.pixels = config.resolution;
                    pending.model = job.model;
                    pending.language = job.english ? "en" : "ru";
                    preview = images[0];
                    string body = LocalModel.Payload(pending, job, images);
                    cancellation = new CancellationTokenSource();
                    request = LocalModel.Generate(config.port, token, body, job, cancellation.Token);
                    status = "LM Studio · " + Path.GetFileName(activePath);
                    return;
                }
                // A metadata-only refresh must not erase a valid description.
                if (previous != null && previous.hash == hash && previous.HasCaption)
                {
                    previous.path = activePath;
                    previous.error = "";
                    pending = previous;
                }
            }
            catch (Exception ex) when (!(ex is IOException) || ex is InvalidDataException)
            {
                pending ??= new Entry { guid = id, path = activePath, type = type?.Name, hash = hash };
                pending.error = ex.Message;
            }
            Finish(analyze);
        }

        void Receive()
        {
            bool list = fetching;
            string response;
            try { response = request.GetAwaiter().GetResult(); }
            finally { ClearRequest(); }
            if (list)
            {
                models = LocalModel.Models(response);
                if (models.Length == 1) config.model = models[0];
                status = models.Length == 0
                    ? L("Load a vision model in LM Studio first.", "Сначала загрузите модель со зрением в LM Studio.")
                    : L("Loaded vision models", "Загружено моделей со зрением") + " · " + models.Length;
                return;
            }
            if (AssetDatabase.GUIDToAssetPath(pending.guid) != activePath || Catalog.Hash(activePath) != pending.hash)
            {
                Pause(L("Asset changed. Resume to retry.", "Ресурс изменился. Продолжите для повтора."), true);
                return;
            }
            // Invalid responses pause on this GUID, preserving previous successful work.
            pending.caption = LocalModel.Parse(response);
            Disk.Write(Disk.Thumb(pending.guid), preview);
            preview = null;
            Finish(true);
        }

        void Finish(bool paced)
        {
            Disk.Save(Disk.Record(pending.guid), pending);
            if (pending.HasCaption || (rows.TryGetValue(pending.guid, out var old) && old.HasCaption)) reportDirty = true;
            rows[pending.guid] = pending;
            pending = null;
            revision++;
            if (paced) next = Now + config.Rest(Now - started);
            Advance(true);
        }

        void Advance(bool processed)
        {
            Jobs.Advance(job);
            if (processed) left--;
            status = Path.GetFileName(activePath);
            if (job.Remaining == 0) Pause(L("Queue complete", "Очередь завершена"));
            else if (left <= 0) Pause(L("Batch complete. Resume for the next batch.", "Порция готова. Для следующей нажмите «Продолжить»."));
        }

        internal void Skip()
        {
            if (Running || Connecting || Loading || job.Remaining == 0) return;
            string id = job.ids[job.cursor];
            activePath = AssetDatabase.GUIDToAssetPath(id);
            job.skipped.Add(id);
            try { Advance(false); }
            catch { job.skipped.Remove(id); throw; }
            status = L("Skipped", "Пропущено") + " · " + Path.GetFileName(activePath);
            Interrupted = false;
        }

        public void Dispose()
        {
            Pause();
            gpu.Dispose();
        }
    }
}
