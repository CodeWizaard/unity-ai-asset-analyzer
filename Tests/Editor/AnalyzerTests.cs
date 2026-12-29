using System;
using System.IO;
using NUnit.Framework;

namespace CodeWizaard.AssetAnalyzer.Tests
{
    internal sealed class AnalyzerTests
    {
        [Test]
        public void QuietPacingWaitsFourTimesTheActiveInterval()
        {
            var s = new Settings();
            s.Preset(Workload.Quiet);
            Assert.AreEqual(12, s.Rest(3), .001);
            s.Preset(Workload.Balanced);
            Assert.AreEqual(3, s.Rest(3), .001);
        }

        [Test]
        public void HeatGateDoesNotOscillateAtThreshold()
        {
            Assert.IsTrue(GpuMonitor.NeedsCooling(false, 75, 75));
            Assert.IsTrue(GpuMonitor.NeedsCooling(true, 74, 75));
            Assert.IsFalse(GpuMonitor.NeedsCooling(true, 70, 75));
        }

        [Test]
        public void NewJobIgnoresPreviousCheckpoint()
        {
            var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            var store = new JobStore(dir);
            try
            {
                var first = new QueueState { ids = new[]{"a","b","c"} };
                store.Save(first);
                first.skipped.Add("a");
                store.Advance(first);
                store.Advance(first);
                var resumed = new JobStore(dir).Load();
                Assert.AreEqual("c", resumed.ids[resumed.cursor]);
                Assert.IsTrue(resumed.skipped.Contains("a"));
                store.Save(new QueueState { ids = new[]{"x"} });
                Assert.AreEqual(0, store.Load().cursor);
                Assert.AreEqual(0, store.Load().skipped.Count);
            }
            finally
            {
                File.Delete(Path.Combine(dir,"queue.json"));
                File.Delete(Path.Combine(dir,"progress.json"));
                Directory.Delete(dir);
            }
        }

        [Test]
        public void PlanUsesSameDependenciesAsIndexer()
        {
            var job = new QueueState { ai = true, model = "vision" };
            var row = new Entry { path = "P", hash = "H", language = "ru", model = job.model };
            Stage Check(bool passed = false, bool skip = false, bool visual = true) =>
                QueuePlan.Classify(row,job,passed,skip,"P","H",visual);
            Assert.AreEqual(Stage.Render,Check());
            Assert.AreEqual(Stage.Indexed,Check(true));
            Assert.AreEqual(Stage.Skipped,Check(true,true));
            row.caption = new Caption { description = "Дом" };
            Assert.AreEqual(Stage.Cached,Check());
            Assert.AreEqual(Stage.Caption,Check(true));
            job.force = true;
            Assert.AreEqual(Stage.Render,Check());
            Assert.AreEqual(Stage.Metadata,Check(visual:false));
            row.error = "Missing renderer";
            Assert.AreEqual(Stage.Error,Check(true));
        }

        [Test]
        public void ReportPreservesNamesAndEscapesHtmlAndSpreadsheetCells()
        {
            var row = new Entry { path = "Assets/Seat.prefab", caption = new Caption {
                title = "Скамья", description = "=1+2; \"Двор\" <script>" } };
            string Report(ReportFormat format)
            {
                using var output = new StringWriter();
                CatalogExport.Write(output,format,new[]{row},false);
                return output.ToString();
            }
            StringAssert.Contains("Скамья",Report(ReportFormat.Txt));
            StringAssert.Contains("Seat.prefab",Report(ReportFormat.Txt));
            StringAssert.Contains("&lt;script&gt;",Report(ReportFormat.Html));
            StringAssert.DoesNotContain("<script>",Report(ReportFormat.Html));
            StringAssert.Contains("\"'=1+2; \"\"Двор\"\"",Report(ReportFormat.Csv));
            row.caption = null;
            StringAssert.Contains("Пока без описания",Report(ReportFormat.Txt));
        }

        [Test]
        public void InternalFilesCannotBeExportTargets()
        {
            Assert.IsFalse(CatalogExport.SafeDestination(CatalogExport.LiveFile,"txt"));
            Assert.IsFalse(CatalogExport.SafeDestination(Path.Combine(Disk.Root,"queue.json"),"json"));
            Assert.IsTrue(CatalogExport.SafeDestination(Path.Combine(CatalogExport.Folder,"catalog.json"),"json"));
        }

        [Test]
        public void ListOnlyLoadedVisionInstances()
        {
            var json = @"{""models"":[
                {""capabilities"":{""vision"":true},""loaded_instances"":[{""id"":""vision-cpu""}]},
                {""capabilities"":{""vision"":false},""loaded_instances"":[{""id"":""text""}]},
                {""capabilities"":{""vision"":true},""loaded_instances"":[]}
            ]}";
            CollectionAssert.AreEqual(new[]{"vision-cpu"}, LocalModel.Models(json));
        }

        [Test]
        public void QueueSurvivesTwoAtomicWrites()
        {
            var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var job = new QueueState { ids = new[]{"one","two"}, ai = true, model = "local" };
                Disk.Save(file, job);
                job.cursor = 1;
                Disk.Save(file, job);
                var resumed = Disk.Read<QueueState>(file);
                Assert.AreEqual(1, resumed.Remaining);
                Assert.AreEqual("two", resumed.ids[resumed.cursor]);
                Assert.IsTrue(resumed.ai);
                Assert.AreEqual("local", resumed.model);
            }
            finally { File.Delete(file); }
        }

        [Test]
        public void CacheAccountsForModeModelLanguageAndDependencies()
        {
            var row = new Entry { path = "P", hash = "H", model = "A", language = "ru" };
            var job = new QueueState { model = "A" };
            Assert.IsTrue(Catalog.Reuse(row,"P","H",job,true));
            job.ai = true;
            Assert.IsFalse(Catalog.Reuse(row,"P","H",job,true));
            row.caption = new Caption { description = "Metal railing" };
            Assert.IsTrue(Catalog.Reuse(row,"P","H",job,true));
            Assert.IsFalse(Catalog.Reuse(row,"P","new",job,true));
            job.english = true;
            Assert.IsFalse(Catalog.Reuse(row,"P","H",job,true));
            job.english = false;
            job.model = "B";
            Assert.IsFalse(Catalog.Reuse(row,"P","H",job,true));
        }

        [Test]
        public void CaptionAndSearchRoundTrip()
        {
            var row = new Entry { path = "Assets/House.prefab", caption = LocalModel.Parse(
                "{\"choices\":[{\"message\":{\"content\":\"{\\\"title\\\":\\\"Дом\\\",\\\"description\\\":\\\"Красная крыша\\\",\\\"tags\\\":[\\\"кирпич\\\"]}\"}}]}") };
            Assert.IsTrue(row.Matches("КИРПИЧ house крыша"));
            Assert.IsFalse(row.Matches("кирпич гараж"));
            Assert.Throws<InvalidDataException>(()=>LocalModel.Parse("{\"choices\":[]}"));
            Assert.Throws<InvalidDataException>(()=>Disk.Record("../other"));
        }
    }
}
