using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodeWizaard.AssetAnalyzer
{
    internal sealed class AnalyzerWindow : EditorWindow
    {
        Indexer worker;
        Settings S => worker.config;
        string search = "", selected, initError, lastStatus;
        bool advanced, force, allForExport;
        int page, filter, queueFilter, described, errors, countRevision = -1;
        string queueSearch = "", notice = "", lastExport;
        Vector2 queueScroll;
        readonly QueuePlan plan = new QueuePlan();
        int planVersion = -1;
        int[] visible = Array.Empty<int>();
        Entry previewRow;
        bool Busy => worker.Running || worker.Connecting || worker.Loading;
        Color Accent => EditorGUIUtility.isProSkin ? new Color(.36f,.84f,.72f) : new Color(.03f,.38f,.34f);
        Color Muted => EditorGUIUtility.isProSkin ? new Color(.72f,.75f,.79f) : new Color(.28f,.30f,.35f);
        Color Orange => EditorGUIUtility.isProSkin ? new Color(1f,.73f,.37f) : new Color(.65f,.30f,.04f);
        string[] Scopes => S.english ? new[]{"Prefabs","Visual assets","All assets","Selected files"}
            : new[]{"Префабы","Модели, меши, материалы и текстуры","Все ресурсы","Выбранные файлы"};
        Vector2 scroll, list, detail;
        Texture2D image;
        Entry[] filtered = Array.Empty<Entry>();
        int version = -1;
        double repaint;
        string L(string en, string ru) => worker.L(en, ru);

        [MenuItem("Tools/AI Asset Analyzer")]
        public static void Open()
        {
            var window = GetWindow<AnalyzerWindow>("AI Asset Analyzer");
            window.minSize = new Vector2(570, 460);
            window.Show();
        }

        void OnEnable()
        {
            try
            {
                worker = new Indexer();
                version = countRevision = planVersion = -1;
                minSize = new Vector2(570,460);
                plan.Reset(worker.job);
                if (worker.job.ids.Length == 0) page = 2;
                EditorApplication.projectChanged += Rescan;
                initError = null;
                EditorApplication.update += Pump;
                EditorApplication.playModeStateChanged += PlayMode;
            }
            catch (Exception e) { initError = e.Message; }
        }

        void OnDisable()
        {
            EditorApplication.projectChanged -= Rescan;
            EditorApplication.update -= Pump;
            EditorApplication.playModeStateChanged -= PlayMode;
            if (worker != null)
            {
                worker.Dispose();
                try { worker.SaveConfig(); }
                catch (Exception e) { Debug.LogError(e.Message); }
            }
            if (image) DestroyImmediate(image);
        }

        void PlayMode(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode) worker.Pause();
        }

        void Pump()
        {
            worker.Tick();
            plan.Tick(worker);
            var now = EditorApplication.timeSinceStartup;
            if (now < repaint) return;
            repaint = now + .4;
            if (S.watchGpu) worker.gpu.Poll(S.device, now);
            if (Busy || countRevision != worker.revision || plan.scanned < plan.items.Length || (page == 0 && planVersion != plan.revision) || S.watchGpu || worker.status != lastStatus)
                Repaint();
            lastStatus = worker.status;
        }

        void InvokeSafe(Action action)
        {
            try { action(); }
            catch (Exception e) { worker.Fail(e); }
            Repaint();
        }

        void OnGUI()
        {
            if (initError != null || worker == null)
            {
                EditorGUILayout.HelpBox(initError ?? "Initialization failed", MessageType.Error);
                return;
            }
            var job = worker.job;
            if (countRevision != worker.revision)
            {
                countRevision = worker.revision;
                described = worker.rows.Values.Count(e => e.HasCaption);
                errors = worker.Errors;
            }
            GUILayout.Space(5);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(6);
                GUILayout.Label("AI Asset Analyzer", Style(EditorStyles.boldLabel, 15, Accent), GUILayout.Height(24));
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(L("Open folder","Открыть папку"), GUILayout.Width(135), GUILayout.Height(23)))
                    OpenFolder(Disk.Root);
                if (GUILayout.Button(S.english ? "RU" : "EN", GUILayout.Width(38), GUILayout.Height(23)))
                {
                    S.english = !S.english;
                    InvokeSafe(worker.SaveConfig);
                    worker.RefreshReport();
                }
                GUILayout.Space(6);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                Metric(L("In catalog","В каталоге"),worker.rows.Count,Muted,0);
                Metric(L("Described","С описанием"),described,Accent,1);
                Metric(L("Without description","Без описания"),worker.rows.Count-described,Muted,2);
                Metric(L("Errors","Ошибки"),errors,errors > 0 ? Orange : Muted,3);
            }
            GUILayout.Space(3);
            int nextPage = GUILayout.Toolbar(page, S.english ? new[]{"Queue","Catalog","Settings","Export"}
                : new[]{"Очередь","Каталог","Настройки","Экспорт"}, GUILayout.Height(27));
            if (nextPage != page) Switch(nextPage);
            scroll = EditorGUILayout.BeginScrollView(scroll);
            GUILayout.Space(5);
            if (worker.Loading) EditorGUILayout.HelpBox(L("Reading catalog…","Чтение каталога…"),MessageType.Info);
            if (worker.Interrupted)
                EditorGUILayout.HelpBox(worker.status, MessageType.Warning);
            if (worker.WaitingForMemory)
                EditorGUILayout.HelpBox(worker.status + "\n" + L(
                    "Scanning resumes automatically when memory is available. If this persists, pause, open a lighter scene or reload the model in LM Studio with a smaller context and lower GPU Offload, then resume.",
                    "Когда память освободится, сканирование продолжится автоматически. Если долго ждёте, нажмите «Пауза», откройте лёгкую сцену или перезагрузите модель в LM Studio с меньшими Context Length и GPU Offload. Затем нажмите «Продолжить»."),
                    MessageType.Warning);
            if (page == 0) DrawQueue();
            else if (page == 1) DrawCatalog();
            else if (page == 2) DrawSettings();
            else DrawExport();
            EditorGUILayout.EndScrollView();
        }

        static GUIStyle Style(GUIStyle basis, int size, Color color)
        {
            var style = new GUIStyle(basis) { fontSize = size, alignment = TextAnchor.MiddleLeft };
            style.normal.textColor = color;
            return style;
        }

        void Rescan()
        {
            plan.Reset(worker.job);
            planVersion = -1;
            Repaint();
        }

        void Switch(int index)
        {
            page = index;
            scroll = Vector2.zero;
            notice = "";
            Repaint();
        }

        void Metric(string title, int number, Color color, int index)
        {
            var r = GUILayoutUtility.GetRect(1, 49, GUILayout.ExpandWidth(true));
            EditorGUI.DrawRect(r,new Color(color.r,color.g,color.b,.085f));
            GUI.Label(new Rect(r.x+9,r.y+2,r.width-12,23),number.ToString(),Style(EditorStyles.boldLabel,17,color));
            GUI.Label(new Rect(r.x+9,r.y+25,r.width-10,19),title,EditorStyles.miniLabel);
            if (GUI.Button(r,GUIContent.none,GUIStyle.none))
            {
                filter = index;
                search = "";
                list = Vector2.zero;
                version = -1;
                Switch(1);
            }
            EditorGUIUtility.AddCursorRect(r,MouseCursor.Link);
        }

        string StageName(Stage state)
        {
            switch (state)
            {
                case Stage.Render: return L("Render + AI","Рендер + ИИ");
                case Stage.Metadata: return L("Index","Индексация");
                case Stage.Cached: return L("Reuse","Из кеша");
                case Stage.Missing: return L("Missing","Нет файла");
                case Stage.Caption: return L("Described","Есть описание");
                case Stage.Indexed: return L("Indexed","В каталоге");
                case Stage.Error: return L("Error","Ошибка");
                case Stage.Skipped: return L("Skipped","Пропущено");
                default: return L("Check","Проверить");
            }
        }

        void DrawQueue()
        {
            var job = worker.job;
            int total = job.ids.Length;
            bool waiting = job.Remaining > 0;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(total == 0 ? L("No queue yet","Очередь ещё не создана") :
                        Scopes[(int)job.scope] + "   /   " + (job.ai ? job.model + (job.english ? " · EN" : " · RU") :
                            L("Metadata only","Только метаданные")),EditorStyles.boldLabel);
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button(L("New queue","Новая очередь"),GUILayout.Width(130))) Switch(2);
                }
                if (total == 0)
                {
                    EditorGUILayout.HelpBox(L("Select a source and model in Settings, then prepare a queue.",
                        "Выберите ресурсы и модель в настройках, затем нажмите «Собрать очередь»."),MessageType.Info);
                    return;
                }
                var bar = EditorGUILayout.GetControlRect(false, 20);
                EditorGUI.ProgressBar(bar,(float)job.cursor/total,L("Reviewed","Пройдено") + $"  {job.cursor} / {total}     " +
                    L("Remaining","Осталось") + $"  {job.Remaining}");
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope((!Busy && !waiting) || worker.Loading || EditorApplication.isPlayingOrWillChangePlaymode))
                    {
                        var old = GUI.backgroundColor;
                        GUI.backgroundColor = worker.Running ? Orange : Accent;
                        if (GUILayout.Button(worker.Running || worker.Connecting ? L("Pause","Пауза") :
                            !waiting ? L("Queue complete","Очередь завершена") : job.cursor == 0 ? L("Start","Начать") :
                            L("Resume","Продолжить"),GUILayout.Height(27)))
                            InvokeSafe(() => { if (worker.Running || worker.Connecting) worker.Pause(); else worker.Resume(); });
                        GUI.backgroundColor = old;
                    }
                    using (new EditorGUI.DisabledScope(Busy || !waiting))
                        if (GUILayout.Button(L("Skip one","Пропустить"),GUILayout.Width(105),GUILayout.Height(27))) InvokeSafe(worker.Skip);
                    using (new EditorGUI.DisabledScope(worker.Running))
                    {
                        GUILayout.Label(L("Batch","За раз"),GUILayout.Width(50),GUILayout.Height(27));
                        S.batch = Mathf.Clamp(EditorGUILayout.IntField(S.batch,GUILayout.Width(60),GUILayout.Height(25)),0,1000000);
                    }
                }
                string hint = S.batch == 0 ? L("To end","До конца") : worker.Running ?
                    L("Left in batch","В порции осталось") + $" · {worker.BatchLeft}" : L("0 = all","0 = все");
                GUILayout.Label(hint + (job.ai ? $"    /    {S.resolution} px × {S.views}   ·   {S.duty}%    /    " +
                    (S.watchGpu ? worker.gpu.Readout : L("Timed pacing","По таймеру")) : ""),EditorStyles.miniLabel);
                if (!worker.WaitingForMemory && !worker.Interrupted) GUILayout.Label(worker.status,EditorStyles.wordWrappedLabel);
                if (waiting)
                {
                    var path = AssetDatabase.GUIDToAssetPath(job.ids[job.cursor]);
                    string prefix = worker.Analyzing ? L("AI is describing","ИИ описывает") : L("Next","На очереди");
                    GUILayout.Label(new GUIContent(prefix+"    "+Path.GetFileName(path),path),Style(EditorStyles.boldLabel,12,Accent));
                }
            }

            var n = plan.Count(Stage.Render) - (worker.Analyzing && plan.items.Length > job.cursor &&
                plan.items[job.cursor]?.stage == Stage.Render ? 1 : 0);
            if (plan.scanned < total)
                GUILayout.Label(L("Checking dependencies","Проверка зависимостей") + $"   {plan.scanned} / {total}");
            else
                GUILayout.Label(L("Ahead","Впереди") + "    " + StageName(Stage.Render) + $"  {n}     /     " +
                    StageName(Stage.Metadata) + $"  {plan.Count(Stage.Metadata)}     /     " + StageName(Stage.Cached) +
                    $"  {plan.Count(Stage.Cached)}",EditorStyles.boldLabel);
            if (plan.Repeats > 0)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    var why = L("Updating existing descriptions","Повторный анализ") + $" · {plan.Repeats}";
                    if (plan.ModelChanges > 0) why += L("    /    Different model ID","    /    Другой ID модели") + $" · {plan.ModelChanges}";
                    GUILayout.Label(why,Style(EditorStyles.label,11,Orange));
                    if (GUILayout.Button(L("View","Показать"),EditorStyles.miniButton,GUILayout.Width(86)))
                    {
                        queueFilter = 7;
                        queueSearch = "";
                        planVersion = -1;
                        queueScroll = Vector2.zero;
                    }
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                queueFilter = EditorGUILayout.Popup(queueFilter,S.english ?
                    new[]{"Remaining","Render + AI","Metadata","Reuse","Reviewed","Errors and skips","All","Reanalyze"} :
                    new[]{"Осталось","Рендер + ИИ","Индексация","Из кеша","Пройдено","Ошибки и пропуски","Вся очередь","Повторный анализ"}, GUILayout.Width(160));
                queueSearch = EditorGUILayout.TextField(queueSearch,EditorStyles.toolbarSearchField);
                if (EditorGUI.EndChangeCheck()) { planVersion = -1; queueScroll = Vector2.zero; }
                if (GUILayout.Button(L("Refresh","Обновить"), GUILayout.Width(86))) Rescan();
            }
            if (planVersion != plan.revision)
            {
                planVersion = plan.revision;
                visible = Enumerable.Range(0,plan.scanned).Where(Visible).ToArray();
            }
            float height = Mathf.Max(135,position.height-(plan.Repeats > 0 ? 324 : 302));
            var area = GUILayoutUtility.GetRect(1,height,GUILayout.ExpandWidth(true));
            queueScroll = GUI.BeginScrollView(area, queueScroll, new Rect(0,0,area.width-18,visible.Length*26));
            int start = Mathf.Max(0,(int)queueScroll.y/26);
            var muted = Style(EditorStyles.label,11,Muted);
            var green = Style(EditorStyles.boldLabel,11,Accent);
            var orange = Style(EditorStyles.boldLabel,11,Orange);
            for (int i = start; i < Mathf.Min(visible.Length,start+(int)(height/26)+2); i++)
            {
                int index = visible[i];
                var item = plan.items[index];
                var r = new Rect(0,i*26,area.width-18,25);
                bool current = index == job.cursor;
                if (current || i%2==0) EditorGUI.DrawRect(r,current ? new Color(.2f,.75f,.62f,.15f) : new Color(.5f,.5f,.5f,.07f));
                GUI.Label(new Rect(6,r.y,46,25),(index+1).ToString(),muted);
                bool error = item.stage == Stage.Error || item.stage == Stage.Missing || item.stage == Stage.Unknown;
                var stage = current && worker.Analyzing ? L("AI working","ИИ описывает") :
                    item.repeat ? L("Reanalyze","Повторно") : StageName(item.stage);
                GUI.Label(new Rect(50,r.y,116,25),stage,error ? orange : current || item.stage == Stage.Caption ? green : muted);
                GUI.Label(new Rect(168,r.y,r.width-173,25),new GUIContent(item.name,item.path));
                if (GUI.Button(r,GUIContent.none,GUIStyle.none))
                {
                    if (worker.rows.ContainsKey(item.id))
                    {
                        selected = item.id;
                        search = item.name;
                        filter = 0;
                        version = -1;
                        list = detail = Vector2.zero;
                        Switch(1);
                    }
                    else if (!string.IsNullOrEmpty(item.path)) EditorGUIUtility.PingObject(AssetDatabase.LoadMainAssetAtPath(item.path));
                }
            }
            GUI.EndScrollView();
            if (visible.Length == 0 && plan.scanned == total) GUI.Label(area,
                waiting ? L("No matching items","Нет совпадений") : L("See Reviewed for results","Результаты доступны в фильтре «Пройдено»"),EditorStyles.centeredGreyMiniLabel);
        }

        bool Visible(int index)
        {
            var item = plan.items[index];
            if (!string.IsNullOrEmpty(queueSearch) && (item.path ?? item.name).IndexOf(queueSearch,StringComparison.OrdinalIgnoreCase)<0) return false;
            switch (queueFilter)
            {
                case 0: return index >= worker.job.cursor;
                case 1: return item.stage == Stage.Render;
                case 2: return item.stage == Stage.Metadata;
                case 3: return item.stage == Stage.Cached;
                case 4: return index < worker.job.cursor;
                case 5: return item.stage == Stage.Error || item.stage == Stage.Skipped || item.stage == Stage.Unknown || item.stage == Stage.Missing;
                case 7: return item.repeat;
                default: return true;
            }
        }

        void DrawSettings()
        {
            bool busy = Busy;
            var job = worker.job;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                GUILayout.Label(L("Source for a new queue","Ресурсы для новой очереди"),EditorStyles.boldLabel);
                using (new EditorGUI.DisabledScope(busy))
                {
                    S.scope = (Scope)EditorGUILayout.Popup(L("Source","Ресурсы"), (int)S.scope, Scopes);
                    S.ai = EditorGUILayout.ToggleLeft(L("Generate descriptions with LM Studio","Создать описания через LM Studio"), S.ai);
                    force = EditorGUILayout.ToggleLeft(L("Reprocess unchanged assets","Повторно обработать неизменённые ресурсы"), force);
                }
                if (S.ai || (job.ai && job.Remaining > 0))
                {
                    using (new EditorGUI.DisabledScope(busy))
                    {
                        using (new EditorGUILayout.HorizontalScope())
                        {
                            S.port = Mathf.Clamp(EditorGUILayout.IntField("127.0.0.1", S.port),1,65535);
                            if (GUILayout.Button(L("List models","Получить модели"), GUILayout.Width(165))) InvokeSafe(worker.Connect);
                        }
                        worker.token = EditorGUILayout.PasswordField(L("Token (optional)","Токен (если нужен)"), worker.token);
                        S.model = EditorGUILayout.TextField(L("Model ID","ID модели"), S.model);
                        if (worker.models.Length > 0)
                        {
                            int pick = EditorGUILayout.Popup(L("Available","Доступные"),Array.IndexOf(worker.models,S.model),worker.models);
                            if (pick >= 0) S.model = worker.models[pick];
                        }
                    }
                    EditorGUILayout.HelpBox(L(
                        "Local vision model required. Only previews, names and technical details go to the server. Other types get metadata only.",
                        "Нужна модель со зрением. На локальный сервер уходят превью, имена и технические данные. Для прочих типов сохраняются только метаданные."), MessageType.Info);
                }

            }

            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUI.BeginChangeCheck();
                using (new EditorGUILayout.HorizontalScope())
                {
                    var mode = (Workload)EditorGUILayout.Popup(L("Pacing","Нагрузка"), (int)S.profile,
                        S.english ? new[]{"Quiet","Balanced","Fast","Custom"} : new[]{"Тихая","Обычная","Быстрая","Своя"});
                    if (mode != S.profile) S.Preset(mode);
                    GUILayout.Label($"{S.duty}%   ·   {S.resolution}px × {S.views}", EditorStyles.miniLabel, GUILayout.Width(140));
                }
                using (new EditorGUI.DisabledScope(worker.Running))
                    S.batch = Mathf.Clamp(EditorGUILayout.IntField(L("Batch (0 = all)","За раз (0 = все)"), S.batch), 0, 1000000);
                advanced = EditorGUILayout.Foldout(advanced, L("GPU and delays","GPU и интервалы"), true);
                if (advanced)
                {
                    EditorGUI.BeginChangeCheck();
                    S.duty = EditorGUILayout.IntSlider(L("Active time (%)","Доля времени (%)"),S.duty,5,100);
                    S.resolution = EditorGUILayout.IntPopup(L("Longest side","Длинная сторона"),S.resolution,
                        new[]{"256","384","512","768","1024"},new[]{256,384,512,768,1024});
                    S.views = EditorGUILayout.IntSlider(L("3D views","Ракурсов 3D"),S.views,1,4);
                    if (EditorGUI.EndChangeCheck()) S.profile = Workload.Custom;
                    EditorGUILayout.HelpBox(L("Duty cycle controls rest after each AI job. It cannot cap peak GPU usage.",
                        "Это доля времени работы с учётом перерывов. Пиковая загрузка GPU может достигать 100%."), MessageType.None);
                    S.watchGpu = EditorGUILayout.ToggleLeft(L("Monitor NVIDIA via NVML","Контроль NVIDIA через NVML"), S.watchGpu);
                    if (S.watchGpu)
                    {
                        S.device = EditorGUILayout.IntSlider(L("GPU index","Номер GPU"),S.device,0,15);
                        S.busy = EditorGUILayout.IntSlider(L("Wait at load (%)","Ждать при загрузке (%)"),S.busy,10,100);
                        S.minFree = EditorGUILayout.IntSlider(L("Free MiB required","Запас памяти (МиБ)"),S.minFree,0,8192);
                        S.temperature = EditorGUILayout.IntSlider(L("Pause at °C","Пауза при °C"),S.temperature,45,90);
                    }
                }
                if (EditorGUI.EndChangeCheck()) Repaint();
                if (S.watchGpu) GUILayout.Label(worker.gpu.Readout, EditorStyles.miniLabel);
            }

            EditorGUILayout.HelpBox(L("Preparing a queue saves the source, model and language. Pacing applies to the current queue. A batch of 0 runs to the end.",
                "Сбор очереди фиксирует ресурсы, модель и язык. Нагрузка применяется и к текущей очереди. Размер порции 0 означает работу до конца."),MessageType.None);
            GUILayout.Label(worker.status,EditorStyles.wordWrappedLabel);
            using (new EditorGUI.DisabledScope(busy || EditorApplication.isPlayingOrWillChangePlaymode))
                if (GUILayout.Button(L("Prepare queue","Собрать очередь"), GUILayout.Height(30))) InvokeSafe(Prepare);
            if (job.Remaining > 0 && GUILayout.Button(L("Back to saved queue","Вернуться к текущей очереди"))) Switch(0);
        }

        void Prepare()
        {
            if (worker.job.Remaining > 0 && !EditorUtility.DisplayDialog("AI Asset Analyzer",
                L("Replace the unfinished queue? Saved results will stay.", "Заменить незавершённую очередь? Результаты сохранятся."),
                L("Replace","Заменить"), L("Cancel","Отмена"))) return;
            var ids = Catalog.Discover(S.scope);
            worker.Prepare(ids, force);
            if (ids.Length == 0) return;
            worker.SaveConfig();
            queueFilter = 0;
            queueSearch = "";
            queueScroll = Vector2.zero;
            Rescan();
            Switch(0);
            force = false;
        }

        void OpenFolder(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                EditorUtility.OpenWithDefaultApp(path);
            }
            catch (Exception ex) { ShowNotification(new GUIContent(ex.Message)); }
        }

        void DrawExport()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                GUILayout.Label(L("Live text file","Текстовый файл с готовыми описаниями"),EditorStyles.boldLabel);
                GUILayout.Label(L("Title, original filename, description. Refreshed automatically. Export a copy before editing.",
                    "Название, имя файла и описание. Обновляется автоматически. Для ручных правок экспортируйте копию."),EditorStyles.wordWrappedLabel);
                EditorGUILayout.SelectableLabel(CatalogExport.LiveFile,EditorStyles.wordWrappedMiniLabel,GUILayout.Height(37));
                if (!string.IsNullOrEmpty(worker.reportError))
                    EditorGUILayout.HelpBox(worker.reportError,MessageType.Warning);
                using (new EditorGUI.DisabledScope(worker.Loading))
                    if (GUILayout.Button(L("Open Descriptions.txt","Открыть Descriptions.txt"),GUILayout.Height(28)))
                    {
                        worker.RefreshReport();
                        if (worker.reportError.Length == 0) EditorUtility.OpenWithDefaultApp(CatalogExport.LiveFile);
                    }
            }
            GUILayout.Space(6);
            GUILayout.Label(L("Save a separate copy","Сохранить отдельную копию"),EditorStyles.boldLabel);
            allForExport = GUILayout.Toolbar(allForExport ? 1 : 0, new[]{
                L("Described","С описанием") + $"  ·  {described}",
                L("Entire catalog","Весь каталог") + $"  ·  {worker.rows.Count}"},GUILayout.Height(25)) == 1;
            using (new EditorGUI.DisabledScope(worker.Loading || (allForExport ? worker.rows.Count : described) == 0))
            {
                ExportButton(ReportFormat.Txt,L("TXT     Names and descriptions","TXT     Названия и описания"));
                ExportButton(ReportFormat.Html,L("HTML     Gallery with embedded previews","HTML     Галерея со встроенными превью"));
                ExportButton(ReportFormat.Csv,L("CSV     Spreadsheet for Excel","CSV     Таблица для Excel"));
                ExportButton(ReportFormat.Json,L("JSON     Complete record fields","JSON     Все поля карточек"));
            }
            if (!allForExport && described == 0)
                GUILayout.Label(L("Choose Entire catalog to include metadata.","Выберите «Весь каталог» для выгрузки метаданных."), EditorStyles.wordWrappedLabel);
            if (!string.IsNullOrEmpty(notice)) EditorGUILayout.HelpBox(notice,MessageType.Info);
            if (!string.IsNullOrEmpty(lastExport) && File.Exists(lastExport) &&
                GUILayout.Button(L("Show last export","Показать последний экспорт"))) EditorUtility.RevealInFinder(lastExport);
            GUILayout.Space(8);
            GUILayout.Label(L("Local storage","Где хранятся данные"),EditorStyles.boldLabel);
            EditorGUILayout.SelectableLabel(Disk.Root,EditorStyles.wordWrappedLabel,GUILayout.Height(36));
            GUILayout.Label(L("records — catalog cards   ·   thumbs — previews   ·   Exports — reports",
                "records — карточки   ·   thumbs — превью   ·   Exports — отчёты"),EditorStyles.wordWrappedLabel);
            GUILayout.Label(L("queue.json and progress.json store your position. Keep these files to resume later.",
                "queue.json и progress.json нужны для продолжения работы. Сохраните оба файла."),EditorStyles.wordWrappedMiniLabel);
            if (GUILayout.Button(L("Show reports folder","Показать папку отчётов"))) OpenFolder(CatalogExport.Folder);
        }

        void ExportButton(ReportFormat format, string label)
        {
            if (!GUILayout.Button(label,GUILayout.Height(28))) return;
            try
            {
                Directory.CreateDirectory(CatalogExport.Folder);
                string ext = format.ToString().ToLowerInvariant();
                string path = EditorUtility.SaveFilePanel(L("Save a copy","Сохранить копию"),CatalogExport.Folder,
                    allForExport ? "catalog" : "captions",ext);
                if (string.IsNullOrEmpty(path)) return;
                if (!CatalogExport.SafeDestination(path,ext))
                {
                    notice = L("Choose a new file outside the internal catalog or in Exports.",
                        "Выберите отдельный файл вне служебного каталога или в папке Exports.");
                    return;
                }
                var rows = CatalogExport.Sorted(worker.rows.Values.Where(e => allForExport || e.HasCaption));
                CatalogExport.Save(path,format,rows,S.english);
                lastExport = path;
                notice = L("Saved","Сохранено") + $" · {rows.Length}\n{path}";
            }
            catch (Exception ex) { notice = ex.GetBaseException().Message; }
        }

        void DrawCatalog()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                filter = EditorGUILayout.Popup(filter,S.english ?
                    new[]{"All","Described","Without description","Errors"} :
                    new[]{"Все","С описанием","Без описания","Ошибки"},GUILayout.Width(148));
                search = EditorGUILayout.TextField(search, EditorStyles.toolbarSearchField);
                if (EditorGUI.EndChangeCheck()) { version = -1; list = Vector2.zero; }
            }
            if (version != worker.revision)
            {
                version = worker.revision;
                filtered = CatalogExport.Sorted(worker.rows.Values.Where(e =>
                    (filter == 0 || (filter == 1 && e.HasCaption) || (filter == 2 && !e.HasCaption) ||
                    (filter == 3 && !string.IsNullOrEmpty(e.error))) && e.Matches(search)));
                if (!filtered.Any(e => e.guid == selected))
                {
                    selected = filtered.FirstOrDefault()?.guid;
                    detail = Vector2.zero;
                }
            }
            GUILayout.Label(L("Matches","Найдено") + $" · {filtered.Length}",EditorStyles.miniLabel);
            if (filtered.Length == 0) return;
            float height = Mathf.Max(245, position.height - 185);
            using (new EditorGUILayout.HorizontalScope(GUILayout.Height(height)))
            {
                Rect area = GUILayoutUtility.GetRect(position.width*.44f, height, GUILayout.ExpandWidth(false));
                const int line = 43;
                list = GUI.BeginScrollView(area, list, new Rect(0,0,area.width-18,filtered.Length*line));
                int start = Mathf.Max(0, (int)list.y/line);
                var green = Style(EditorStyles.boldLabel,12,Accent);
                var plain = Style(EditorStyles.label,12,Muted);
                for (int i = start; i < Mathf.Min(filtered.Length,start+(int)(height/line)+2); i++)
                {
                    var row = filtered[i];
                    var r = new Rect(0,i*line,area.width-18,line-1);
                    bool error = !string.IsNullOrEmpty(row.error);
                    if (selected == row.guid || i%2 == 0)
                        EditorGUI.DrawRect(r,selected == row.guid ? new Color(.2f,.75f,.62f,.16f) : new Color(.5f,.5f,.5f,.08f));
                    string file = Path.GetFileName(row.path);
                    GUI.Label(new Rect(7,r.y,r.width-12,22),new GUIContent(row.HasCaption ? row.caption.title : file,row.path),
                        row.HasCaption ? green : plain);
                    string caption = error ? StageName(Stage.Error) : row.HasCaption ? "AI    " + file : L("Metadata only","Только метаданные");
                    GUI.Label(new Rect(7,r.y+21,r.width-12,19),caption,EditorStyles.miniLabel);
                    if (GUI.Button(r,GUIContent.none,GUIStyle.none))
                    {
                        selected = row.guid;
                        detail = Vector2.zero;
                    }
                }
                GUI.EndScrollView();
                detail = EditorGUILayout.BeginScrollView(detail, GUILayout.Height(height));
                if (selected != null && worker.rows.TryGetValue(selected, out var item))
                {
                    if (previewRow != item)
                    {
                        previewRow = item;
                        if (image) DestroyImmediate(image);
                        if (item.HasCaption && Disk.HasThumb(item.guid))
                        {
                            try
                            {
                                image = new Texture2D(2,2) { hideFlags = HideFlags.HideAndDontSave };
                                if (!image.LoadImage(File.ReadAllBytes(Disk.Thumb(item.guid)),true)) DestroyImmediate(image);
                            }
                            catch (IOException) { if (image) DestroyImmediate(image); }
                        }
                    }
                    if (image) GUI.DrawTexture(EditorGUILayout.GetControlRect(false, 155),image,ScaleMode.ScaleToFit);
                    if (item.HasCaption)
                    {
                        var c = item.caption;
                        GUILayout.Label(c.category + "   ·   " + item.model,EditorStyles.wordWrappedMiniLabel);
                        GUILayout.Label(c.title,new GUIStyle(EditorStyles.boldLabel){wordWrap=true,fontSize=14});
                        GUILayout.Label(c.description,EditorStyles.wordWrappedLabel);
                        GUILayout.Label(string.Join(" · ",c.tags ?? Array.Empty<string>()),EditorStyles.wordWrappedMiniLabel);
                        GUILayout.Label(L("Idea · ","Идея · ") + c.usage,EditorStyles.wordWrappedLabel);
                        if (GUILayout.Button(L("Copy description","Скопировать описание")))
                            EditorGUIUtility.systemCopyBuffer = c.title + "\n" + c.description;
                    }
                    else GUILayout.Label(L("No description saved","Описание не сохранено"),EditorStyles.boldLabel);
                    GUILayout.Space(5);
                    GUILayout.Label(item.path,EditorStyles.wordWrappedLabel);
                    GUILayout.Label($"{item.type}   ·   {item.bytes/1024f:N1} KiB",EditorStyles.boldLabel);
                    GUILayout.Label(item.details ?? "",EditorStyles.wordWrappedMiniLabel);
                    if (!string.IsNullOrEmpty(item.error)) EditorGUILayout.HelpBox(item.error,MessageType.Warning);
                    if (GUILayout.Button(L("Locate in Project","Найти в Project")))
                    {
                        Selection.activeObject = AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(item.guid));
                        EditorGUIUtility.PingObject(Selection.activeObject);
                    }
                }
                else GUILayout.Label(L("Select an asset to see its details.", "Выберите ресурс в списке, чтобы посмотреть его описание."), EditorStyles.wordWrappedLabel);
                EditorGUILayout.EndScrollView();
            }
        }
    }
}
