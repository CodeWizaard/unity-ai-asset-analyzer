using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Collections.Generic;

namespace CodeWizaard.AssetAnalyzer
{
    internal enum ReportFormat { Txt, Html, Csv, Json }

    internal static class CatalogExport
    {
        internal static string Folder => Path.Combine(Disk.Root, "Exports");
        internal static string LiveFile => Path.Combine(Folder, "Descriptions.txt");

        internal static bool SafeDestination(string path, string extension)
        {
            string file = Path.GetFullPath(path);
            const StringComparison mode = StringComparison.OrdinalIgnoreCase;
            return file.EndsWith("." + extension,mode) && !file.Equals(LiveFile,mode) &&
                (!file.StartsWith(Disk.Root + Path.DirectorySeparatorChar,mode) ||
                 file.StartsWith(Folder + Path.DirectorySeparatorChar,mode));
        }

        internal static Entry[] Sorted(IEnumerable<Entry> rows) =>
            rows.OrderBy(r => r.path, StringComparer.OrdinalIgnoreCase).ToArray();

        internal static void Save(string path, ReportFormat format, Entry[] rows, bool english)
        {
            if (format == ReportFormat.Json)
            {
                Disk.Save(path, new ExportData { assets = rows });
                return;
            }
            // Stream even large HTML reports to disk. Only one thumbnail is in memory at a time.
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            try
            {
                using (var output = new StreamWriter(temp, false, new UTF8Encoding(true)))
                    Write(output, format, rows, english);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        static string Csv(string value)
        {
            value ??= "";
            var clean = value.TrimStart();
            if (clean.Length > 0 && "=+-@".IndexOf(clean[0]) >= 0) value = "'" + value;
            return "\"" + value.Replace("\"","\"\"") + "\"";
        }

        internal static void Write(TextWriter output, ReportFormat format, Entry[] rows, bool english)
        {
            string L(string en, string ru) => english ? en : ru;
            string H(string text) => WebUtility.HtmlEncode(text ?? "");
            string heading = L("Asset catalog", "Каталог ресурсов");
            string summary = $"{L("Assets", "Объектов")} · {rows.Length}     {L("Descriptions", "Описаний")} · {rows.Count(r => r.HasCaption)}";
            if (format == ReportFormat.Csv)
                output.WriteLine(L("File;Title;Description;Category;Tags;Usage;Status;Path;Error",
                    "Файл;Название;Описание;Категория;Теги;Применение;Статус;Путь;Ошибка"));
            if (format == ReportFormat.Txt)
            {
                output.WriteLine(heading);
                output.WriteLine(summary);
                output.WriteLine();
            }
            if (format == ReportFormat.Html)
            {
                output.WriteLine("<!doctype html><html lang='" + L("en","ru") + "'><meta charset='utf-8'><meta name='viewport' content='width=device-width, initial-scale=1'>");
                output.WriteLine("<meta http-equiv='Content-Security-Policy' content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'\"><title>" + heading + "</title>");
                output.WriteLine(@"<style>
body{margin:0 auto;padding:4vw;max-width:1280px;font:16px/1.5 system-ui,sans-serif;background:#f2f4f4;color:#172735}
h1,h2,p{margin:0 0 .55em}h1{font-size:clamp(28px,5vw,46px);letter-spacing:-.04em}h2{font-size:20px;line-height:1.2}
main{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(345px,100%),1fr));gap:20px;margin-top:30px}
article{border-radius:14px;overflow:hidden;background:white;box-shadow:0 2px 6px #19314d0d;overflow-wrap:anywhere;break-inside:avoid}
img{display:block;width:100%;height:258px;object-fit:contain;background:#232932}
section{padding:21px}small{color:#136b63;font-weight:650;display:block;margin-bottom:9px}
footer{font:13px/1.6 monospace;color:#596777;border-top:1px solid #e1e7eb;padding-top:12px;margin-top:16px}
</style><body>");
                output.WriteLine("<h1>" + heading + "</h1><p>" + summary + "</p><main>");
            }
            int index = 0;
            foreach (var row in rows)
            {
                index++;
                var c = row.HasCaption ? row.caption : null;
                string file = Path.GetFileName(row.path);
                string title = string.IsNullOrWhiteSpace(c?.title) ? Path.GetFileNameWithoutExtension(file) : c.title;
                string state = !string.IsNullOrEmpty(row.error) ? L("Error","Ошибка")
                    : row.HasCaption ? L("Described","С описанием") : L("Metadata only","Только метаданные");
                string tags = string.Join(", ", c?.tags ?? Array.Empty<string>());
                string description = c?.description ?? row.error;
                if (string.IsNullOrWhiteSpace(description)) description = L("No description yet.", "Пока без описания.");
                if (format == ReportFormat.Csv)
                    output.WriteLine(string.Join(";", new[]{ file, title, c?.description, c?.category, tags, c?.usage, state, row.path, row.error }.Select(Csv)));
                else if (format == ReportFormat.Txt)
                {
                    output.WriteLine($"{index}. {title}");
                    output.WriteLine(file);
                    output.WriteLine(description);
                    output.WriteLine();
                }
                else if (format == ReportFormat.Html)
                {
                    output.WriteLine("<article>");
                    if (row.HasCaption && Disk.HasThumb(row.guid))
                        output.WriteLine("<img loading='lazy' alt='' src='data:image/jpeg;base64," +
                            Convert.ToBase64String(File.ReadAllBytes(Disk.Thumb(row.guid))) + "'>");
                    output.WriteLine("<section><small>" + H(string.IsNullOrWhiteSpace(c?.category) ? state : c.category) +
                        "</small><h2>" + H(title) + "</h2><p>" + H(description) + "</p>");
                    if (!string.IsNullOrWhiteSpace(tags)) output.WriteLine("<small>" + H(tags) + "</small>");
                    output.WriteLine("<footer>" + H(row.path) + "</footer></section></article>");
                }
            }
            if (format == ReportFormat.Html) output.WriteLine("</main></body></html>");
        }
    }
}
