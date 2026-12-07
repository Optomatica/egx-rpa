// =============================================================================
//  SheetScaleCheck.cs - standalone scale check: how the sheet-driven costs of a
//  session grow with the ROW COUNT, and how much of the SFTP sync is spent on rows
//  that are already CODES_PULLED.
//
//  No test framework in this repo: compile the robot core plus this file into a
//  console exe and run it. Prints one block per sheet size, then a summary table.
//
//    csc /nologo /out:SheetScaleCheck.exe Core\*.cs Tools\SheetScaleCheck.cs ^
//        /r:System.dll /r:System.Core.dll /r:System.Security.dll /r:System.Drawing.dll ^
//        /r:System.Windows.Forms.dll /r:System.IO.Compression.dll ^
//        /r:System.IO.Compression.FileSystem.dll /r:System.Web.Extensions.dll
//    SheetScaleCheck.exe [rows ...] [--docs-max N] [--ls-ms 280] [--get-ms 330]
//                       [--files 2] [--pulled 90] [--new-rows 50]
//
//  What it measures — real core code over a synthetic sheet in the temp folder:
//    read          CsvUtil.ReadCsv                         the primitive under every sheet op
//    normalize     KycSheetAdapter.NormalizeToWorkingSheet once per استعلام (session start)
//    filter        ImportClientSheet + FilterUnprocessed   OperatorFlow.RunPrepared
//    status-write  SheetSync.WriteClientStatus             ONE client's status: whole-file
//                                                          read-modify-write (2-4 per client)
//    merge         SheetMerge.Merge (+N new server rows)   before EVERY push (no periodic timer)
//    rowid-ensure  KycSheetAdapter.EnsureRowIdColumn       before every push (reads all)
//    nids          SftpInbox.ReadSheetNationalIds          feeds the remote docs inventory
//    tracking      RunTracker.SaveTracking                 once per processed client
//    docs-exact / docs-images / docs-walk                  local {NID} tree scans in the sync
//    validate      Validator.ValidateFile                  once per تكويد (needs GDI+)
//
//  The SFTP leg cannot run here. The sync issues ONE `ls` per sheet NID (chunks of 200)
//  and ONE `get` per remote image of every sheet NID (chunks of 40 NIDs), whatever the row
//  status — so the table PROJECTS that time as (measured NID count) x (--ls-ms / --get-ms).
//  The defaults are the 447 ls ≈ 125 s the source itself records (≈0.28 s per command).
//  Fit the two latencies to a real run from its session log (chunk lines carry timestamps).
//
//  Never touches the real inbox, cache, config, docs or state. Exit code 0.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using RbaCore;

namespace RpaTools
{
    internal static class SheetScaleCheck
    {
        private static int _docsMax = 10000;
        private static double _lsMs = 280;
        private static double _getMs = 330;
        private static int _filesPerNid = 2;
        private static int _pulledPercent = 90;
        private static int _newRows = 50;

        private static Action<string, string> _noLog = delegate(string m, string l) { };

        private sealed class Sample
        {
            public int Rows;
            public long Bytes;
            public double Read;
            public double Normalize;
            public double Filter;
            public double StatusWrite;
            public double Merge;
            public double RowIdEnsure;
            public double Nids;
            public double Tracking;
            public double Validate = -1;
            public double DocsExact = -1;
            public double DocsImages = -1;
            public double DocsWalk = -1;
            // Distinct national ids on the sheet (what the inventory listed before the
            // pulled-row filter).
            public int SheetNids;
            // What the inventory lists now: sheet NIDs minus the CODES_PULLED rows.
            public int NidCount;
            public int Unprocessed;
            public int Appended;
        }

        private static int Main(string[] argv)
        {
            List<int> sizes = new List<int>();
            try
            {
                for (int i = 0; i < argv.Length; i++)
                {
                    string a = argv[i];
                    if (a == "--docs-max") { _docsMax = int.Parse(argv[++i], CultureInfo.InvariantCulture); }
                    else if (a == "--ls-ms") { _lsMs = double.Parse(argv[++i], CultureInfo.InvariantCulture); }
                    else if (a == "--get-ms") { _getMs = double.Parse(argv[++i], CultureInfo.InvariantCulture); }
                    else if (a == "--files") { _filesPerNid = int.Parse(argv[++i], CultureInfo.InvariantCulture); }
                    else if (a == "--pulled") { _pulledPercent = int.Parse(argv[++i], CultureInfo.InvariantCulture); }
                    else if (a == "--new-rows") { _newRows = int.Parse(argv[++i], CultureInfo.InvariantCulture); }
                    else { sizes.Add(int.Parse(a, CultureInfo.InvariantCulture)); }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("bad arguments: " + ex.Message);
                return 2;
            }
            if (sizes.Count == 0) { sizes.Add(1000); sizes.Add(5000); sizes.Add(10000); sizes.Add(20000); }

            Console.WriteLine("SheetScaleCheck — " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                " on " + Environment.OSVersion + ", " + (Environment.Is64BitProcess ? "64" : "32") + "-bit");
            Console.WriteLine("  pulled rows: " + _pulledPercent + "%   new server rows per merge: " + _newRows +
                "   images per {NID}: " + _filesPerNid);
            Console.WriteLine("  SFTP model: ls " + _lsMs.ToString("0", CultureInfo.InvariantCulture) +
                " ms x every sheet NID (chunks of 200), get " + _getMs.ToString("0", CultureInfo.InvariantCulture) +
                " ms x every remote image (chunks of 40 NIDs) — PROJECTED, not measured here");

            string root = Path.Combine(Path.GetTempPath(), "rpa-scale-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            List<Sample> samples = new List<Sample>();
            try
            {
                WarmUp(root);
                for (int i = 0; i < sizes.Count; i++)
                {
                    samples.Add(Run(root, sizes[i]));
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }

            PrintSummary(samples);
            return 0;
        }

        // JIT every measured path once so the smallest size is not paying for it.
        private static void WarmUp(string root)
        {
            string dir = Path.Combine(root, "warmup");
            Directory.CreateDirectory(dir);
            string docs = Path.Combine(dir, "docs");
            int pulled;
            int unprocessed;
            List<OrderedDictionary> rows = BuildRows(200, out pulled, out unprocessed);
            string sheet = Path.Combine(dir, "customer_kyc.csv");
            CsvUtil.WriteCsv(sheet, KycSheetAdapter.WorkingColumns, rows);
            Directory.CreateDirectory(Path.Combine(docs, rows[0]["NationalId"].ToString()));
            File.WriteAllBytes(Path.Combine(docs, rows[0]["NationalId"].ToString(), "01.jpg"), new byte[2048]);
            KycSheetAdapter.NormalizeToWorkingSheet(sheet, docs, "1095", _noLog);
            SheetSync.WriteClientStatus(sheet, rows[1]["NationalId"].ToString(), "جديد", "NEW", "warm", true);
            KycSheetAdapter.EnsureRowIdColumn(sheet);
            CsvUtil.WriteCsv(Path.Combine(dir, "server.csv"), KycSheetAdapter.WorkingColumns, rows);
            SheetMerge.Merge(sheet, Path.Combine(dir, "server.csv"), docs, "1095", _noLog);
            int warmSkipped;
            ReadSheetNationalIds(sheet, 100000, out warmSkipped);
            RunTracker.SaveTracking(Path.Combine(dir, "tracking.csv"), BuildTracking(200));
            DocImageCompose.PrepareTree(docs, new BotConfig(), _noLog);
        }

        private static Sample Run(string root, int n)
        {
            string dir = Path.Combine(root, "n" + n);
            Directory.CreateDirectory(dir);
            string docs = Path.Combine(dir, "docs");
            string sheet = Path.Combine(dir, "customer_kyc.csv");

            int pulled;
            int unprocessed;
            List<OrderedDictionary> rows = BuildRows(n, out pulled, out unprocessed);
            Sample s = new Sample();
            s.Rows = n;
            s.Unprocessed = unprocessed;

            bool withDocs = n <= _docsMax;
            if (withDocs)
            {
                double buildDocs = Ms(delegate { BuildDocs(docs, rows, _filesPerNid); });
                Console.WriteLine("[" + n + " rows] local {NID} tree built in " + Fmt(buildDocs) +
                    " (" + n + " folders x " + _filesPerNid + " files)");
            }

            CsvUtil.WriteCsv(sheet, KycSheetAdapter.WorkingColumns, rows);
            s.Bytes = new FileInfo(sheet).Length;

            s.Read = Ms(delegate { CsvUtil.ReadCsv(sheet); });

            string norm = Path.Combine(dir, "norm.csv");
            File.Copy(sheet, norm);
            s.Normalize = Ms(delegate { KycSheetAdapter.NormalizeToWorkingSheet(norm, docs, "1095", _noLog); });

            s.Filter = Ms(delegate
            {
                SheetImportResult imported = SheetSync.ImportClientSheet(sheet);
                int p;
                List<OrderedDictionary> keep = SheetSync.FilterUnprocessed(imported.Rows, out p);
                if (keep.Count != unprocessed) { throw new Exception("filter mismatch"); }
            });

            string firstNew = FirstNewNid(rows);
            s.StatusWrite = Best(3, delegate
            {
                SheetSync.WriteClientStatus(sheet, firstNew, "جديد", "NEW", "scale-check", true);
            });

            s.RowIdEnsure = Ms(delegate { KycSheetAdapter.EnsureRowIdColumn(sheet); });

            // With the pulled-row filter (ReadSheetNationalIds skips CODES_PULLED) this is
            // the count the sync actually inventories: the unprocessed rows only.
            int skippedPulled;
            List<string> nids = ReadSheetNationalIds(sheet, 100000, out skippedPulled);
            s.Nids = Ms(delegate { int k; ReadSheetNationalIds(sheet, 100000, out k); });
            s.NidCount = nids.Count;
            HashSet<string> every = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rows.Count; i++)
            {
                string nid = KycSheetAdapter.ExportNationalId(rows[i]);
                if (nid.Length >= 10) { every.Add(nid); }
            }
            s.SheetNids = every.Count;

            string tracking = Path.Combine(dir, "tracking.csv");
            try
            {
                RunTracker.SaveTracking(tracking, BuildTracking(n));
                s.Tracking = Ms(delegate { RunTracker.SaveTracking(tracking, BuildTracking(n)); });
            }
            catch (Exception ex)
            {
                Console.WriteLine("[" + n + " rows] tracking not measurable here: " + ex.Message);
                s.Tracking = -1;
            }

            if (withDocs)
            {
                s.DocsExact = Ms(delegate
                {
                    for (int i = 0; i < nids.Count; i++) { ClientHasImagesExact(docs, nids[i]); }
                });
                SftpInbox.LastDocsRoot = docs;
                s.DocsImages = Ms(delegate { CountNidsWithImages(docs, nids); });
                BotConfig cfg = new BotConfig();
                s.DocsWalk = Ms(delegate { DocImageCompose.PrepareTree(docs, cfg, _noLog); });

                Type validator = typeof(SheetSync).Assembly.GetType("RbaCore.Validator");
                if (validator != null)
                {
                    MethodInfo validate = validator.GetMethod("ValidateFile", BindingFlags.Public | BindingFlags.Static);
                    try
                    {
                        s.Validate = Ms(delegate { validate.Invoke(null, new object[] { sheet, docs, tracking }); });
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[" + n + " rows] validate not measurable here: " +
                            (ex.InnerException != null ? ex.InnerException.Message : ex.Message));
                        s.Validate = -1;
                    }
                }
            }

            // Last: the merge appends to the working sheet.
            string server = Path.Combine(dir, "server.csv");
            List<OrderedDictionary> serverRows = new List<OrderedDictionary>(rows);
            int extraPulled;
            int extraUnprocessed;
            serverRows.AddRange(BuildRows(_newRows, out extraPulled, out extraUnprocessed, n));
            CsvUtil.WriteCsv(server, KycSheetAdapter.WorkingColumns, serverRows);
            SheetMergeResult merge = null;
            s.Merge = Ms(delegate { merge = SheetMerge.Merge(sheet, server, docs, "1095", _noLog); });
            s.Appended = merge != null ? merge.Appended : -1;

            PrintSample(s, withDocs);
            return s;
        }

        // ---- synthetic data ----------------------------------------------------

        private static List<OrderedDictionary> BuildRows(int n, out int pulled, out int unprocessed)
        {
            return BuildRows(n, out pulled, out unprocessed, 0);
        }

        // Working-sheet shape (the push writes this shape to the server, so it is also
        // the server copy's shape). The first «pulled»% carry CODES_PULLED, the rest NEW.
        private static List<OrderedDictionary> BuildRows(int n, out int pulled, out int unprocessed, int idBase)
        {
            pulled = 0;
            unprocessed = 0;
            List<OrderedDictionary> rows = new List<OrderedDictionary>(n);
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            DateTime baseDate = new DateTime(1960, 1, 1);
            for (int i = 0; i < n; i++)
            {
                string nid;
                do
                {
                    nid = EgyptId.NewEgyptianNationalId(
                        baseDate.AddDays((idBase + i) % 29000), i % 2 == 0 ? "M" : "F");
                } while (!seen.Add(nid));

                OrderedDictionary r = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
                string[] cols = KycSheetAdapter.WorkingColumns;
                for (int c = 0; c < cols.Length; c++) { r.Add(cols[c], ""); }
                bool isPulled = (i * 100) / Math.Max(1, n) < _pulledPercent;
                if (isPulled) { pulled++; } else { unprocessed++; }

                r["RowId"] = (idBase + i + 1).ToString(CultureInfo.InvariantCulture);
                r["BrokerCode"] = "1095";
                r["Name"] = "عميل تجريبي رقم " + i + " محمد أحمد محمود";
                r["NationalId"] = nid;
                r["DateOfBirth"] = "01/01/1980";
                r["Address"] = "مبنى 15 شارع النيل, المعادي, القاهرة";
                r["NationalityCode"] = "21";
                r["Nationality"] = "مصري";
                r["GenderCode"] = i % 2 == 0 ? "1" : "2";
                r["Gender"] = i % 2 == 0 ? "ذكر" : "أنثى";
                r["LegalFormCode"] = "1";
                r["LegalForm"] = "فرد";
                r["SubFormCode"] = "10";
                r["SubForm"] = "طبيعي";
                r["IdTypeCode"] = "7";
                r["IdType"] = "رقم قومى";
                r["IdIssueDate"] = "01/01/2020";
                r["IdExpiryDate"] = "01/01/2030";
                r["Landline"] = "";
                r["Mobile"] = "0101234567" + (i % 10).ToString(CultureInfo.InvariantCulture);
                r["Email"] = "client" + (i + 1).ToString(CultureInfo.InvariantCulture) + "@example.com";
                r["Job"] = "موظف";
                r["GovernorateCode"] = "02";
                r["Governorate"] = "القاهرة";
                r["CountryCode"] = "21";
                r["Country"] = "مصر";
                r["AgentName"] = "";
                r["AgentNationalId"] = "";
                r["DocsFolder"] = nid;
                r["DocsCount"] = _filesPerNid.ToString(CultureInfo.InvariantCulture);
                string code12 = (100000000000L + i).ToString(CultureInfo.InvariantCulture);
                r["الحالة"] = isPulled ? "سحب أكواد" : OperatorDecision.NewAr;
                r["Status"] = isPulled ? "CODES_PULLED" : OperatorDecision.NewEn;
                r["الكود الموحد"] = isPulled ? code12 : "";
                r["NIN"] = isPulled ? code12 : "";
                r["كود 12"] = isPulled ? code12 : "";
                r["CODE12"] = isPulled ? code12 : "";
                r["سبب الرفض"] = "";
                r["RejectReason"] = "";
                r["ملاحظات"] = isPulled ? "سحب الأكواد: F2/F9" : "";
                r["Notes"] = isPulled ? "pull ok" : "";
                r["آخر تحديث"] = "2026-12-07 10:00:00";
                r["LastUpdated"] = "2026-12-07 10:00:00";
                rows.Add(r);
            }
            return rows;
        }

        private static List<OrderedDictionary> BuildTracking(int n)
        {
            List<OrderedDictionary> rows = new List<OrderedDictionary>(n);
            for (int i = 0; i < n; i++)
            {
                OrderedDictionary r = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
                string[] cols = RunTracker.TrackingColumns;
                for (int c = 0; c < cols.Length; c++) { r.Add(cols[c], ""); }
                r["NationalId"] = (28001010000000L + i).ToString(CultureInfo.InvariantCulture);
                r["Name"] = "عميل تجريبي " + i;
                r["Status"] = "VALIDATED";
                r["LastUpdated"] = "2026-12-07 10:00:00";
                rows.Add(r);
            }
            return rows;
        }

        private static void BuildDocs(string docs, List<OrderedDictionary> rows, int filesPerNid)
        {
            byte[] jpg = new byte[2048];
            for (int i = 0; i < jpg.Length; i++) { jpg[i] = (byte)(i * 31); }
            for (int i = 0; i < rows.Count; i++)
            {
                string nid = rows[i]["NationalId"].ToString();
                string folder = Path.Combine(docs, nid);
                Directory.CreateDirectory(folder);
                for (int f = 0; f < filesPerNid; f++)
                {
                    File.WriteAllBytes(Path.Combine(folder, (f + 1).ToString("00", CultureInfo.InvariantCulture) + ".jpg"), jpg);
                }
            }
        }

        private static string FirstNewNid(List<OrderedDictionary> rows)
        {
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                if (!SheetSync.IsAlreadyProcessed(rows[i])) { return rows[i]["NationalId"].ToString(); }
            }
            return rows[rows.Count - 1]["NationalId"].ToString();
        }

        // ---- SftpInbox private helpers, by reflection: measure the real code ------

        // Pulled rows are skipped by the inventory: ids = what it would list, and the
        // count it skipped comes back in «skippedPulled».
        private static List<string> ReadSheetNationalIds(string sheetPath, int max, out int skippedPulled)
        {
            MethodInfo m = typeof(SftpInbox).GetMethod("ReadSheetNationalIds",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (m == null) { throw new Exception("SftpInbox.ReadSheetNationalIds not found"); }
            object[] args = new object[] { sheetPath, max, null };
            List<string> ids = (List<string>)m.Invoke(null, args);
            skippedPulled = (int)args[2];
            return ids;
        }

        private static bool ClientHasImagesExact(string destRoot, string nid)
        {
            MethodInfo m = typeof(SftpInbox).GetMethod("ClientHasImagesExact",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (m == null) { throw new Exception("SftpInbox.ClientHasImagesExact not found"); }
            return (bool)m.Invoke(null, new object[] { destRoot, nid });
        }

        private static int CountNidsWithImages(string cacheDocs, List<string> nids)
        {
            MethodInfo m = typeof(SftpInbox).GetMethod("CountNidsWithImages",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (m == null) { throw new Exception("SftpInbox.CountNidsWithImages not found"); }
            return (int)m.Invoke(null, new object[] { cacheDocs, nids });
        }

        // ---- timing / output ---------------------------------------------------

        private static double Ms(Action a)
        {
            Stopwatch sw = Stopwatch.StartNew();
            a();
            return sw.Elapsed.TotalMilliseconds;
        }

        private static double Best(int times, Action a)
        {
            double best = double.MaxValue;
            for (int i = 0; i < times; i++)
            {
                double ms = Ms(a);
                if (ms < best) { best = ms; }
            }
            return best;
        }

        private static string Fmt(double ms)
        {
            if (ms < 0) { return "   n/a"; }
            if (ms >= 10000) { return (ms / 1000).ToString("0", CultureInfo.InvariantCulture).PadLeft(5) + " s"; }
            return ms.ToString("0", CultureInfo.InvariantCulture).PadLeft(5) + " ms";
        }

        private static int Ceil(int a, int b)
        {
            return (a + b - 1) / b;
        }

        // Projected SFTP leg of the sync, from the code's own batch structure:
        // one `ls` per sheet NID in chunks of 200, then one `get` per remote image in
        // chunks of 40 NIDs. Returns minutes.
        private static double LsMinutes(int nids)
        {
            return nids * _lsMs / 60000.0;
        }

        private static double GetMinutes(int nids)
        {
            return nids * _filesPerNid * _getMs / 60000.0;
        }

        private static void PrintSample(Sample s, bool withDocs)
        {
            Console.WriteLine("[" + s.Rows + " rows, " + (s.Bytes / 1024) + " KB sheet" +
                (withDocs ? "" : ", no local docs tree") + "]");
            Console.WriteLine("  session start   read " + Fmt(s.Read) + "   normalize " + Fmt(s.Normalize) +
                "   filter " + Fmt(s.Filter) + "   nids " + Fmt(s.Nids) + " (" + s.SheetNids + " on the sheet, " +
                s.NidCount + " inventoried)");
            Console.WriteLine("  per client      status-write " + Fmt(s.StatusWrite) +
                "  (x100 clients = " + (s.StatusWrite * 100 / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " s)" +
                "   tracking " + Fmt(s.Tracking));
            Console.WriteLine("  per push        merge+" + s.Appended + " " + Fmt(s.Merge) +
                "   rowid-ensure " + Fmt(s.RowIdEnsure));
            Console.WriteLine("  local docs      exact " + Fmt(s.DocsExact) + "   images " + Fmt(s.DocsImages) +
                "   walk " + Fmt(s.DocsWalk) + "   validate " + Fmt(s.Validate));
        }

        private static void PrintSummary(List<Sample> samples)
        {
            Console.WriteLine();
            Console.WriteLine("CSV / state costs (measured) — ms");
            Console.WriteLine(Line(new string[] { "rows", "sheet KB", "read", "normalize", "filter",
                "status-write", "merge+" + _newRows, "rowid", "tracking" }));
            for (int i = 0; i < samples.Count; i++)
            {
                Sample s = samples[i];
                Console.WriteLine(Line(new string[] {
                    s.Rows.ToString(CultureInfo.InvariantCulture),
                    (s.Bytes / 1024).ToString(CultureInfo.InvariantCulture),
                    Cell(s.Read), Cell(s.Normalize), Cell(s.Filter), Cell(s.StatusWrite),
                    Cell(s.Merge), Cell(s.RowIdEnsure), Cell(s.Tracking) }));
            }

            Console.WriteLine();
            Console.WriteLine("SFTP leg of the sync (PROJECTED: NIDs x latency) — minutes");
            Console.WriteLine("  every sheet NID    = the inventory as built before the pulled-row filter (and after a purge");
            Console.WriteLine("                       that failed to run): all rows, CODES_PULLED included");
            Console.WriteLine("  unprocessed NIDs   = the inventory now (pulled rows skipped) — same count a purge leaves");
            Console.WriteLine(Line(new string[] { "rows", "ls chunks", "get chunks", "ls", "get", "sync",
                "|", "rows", "ls chunks", "get chunks", "ls", "get", "sync" }));
            for (int i = 0; i < samples.Count; i++)
            {
                Sample s = samples[i];
                int nids = s.SheetNids;
                int keep = s.NidCount;
                Console.WriteLine(Line(new string[] {
                    nids.ToString(CultureInfo.InvariantCulture),
                    Ceil(nids, 200).ToString(CultureInfo.InvariantCulture),
                    Ceil(nids, 40).ToString(CultureInfo.InvariantCulture),
                    Min(LsMinutes(nids)), Min(GetMinutes(nids)), Min(LsMinutes(nids) + GetMinutes(nids)),
                    "|",
                    keep.ToString(CultureInfo.InvariantCulture),
                    Ceil(keep, 200).ToString(CultureInfo.InvariantCulture),
                    Ceil(keep, 40).ToString(CultureInfo.InvariantCulture),
                    Min(LsMinutes(keep)), Min(GetMinutes(keep)), Min(LsMinutes(keep) + GetMinutes(keep)) }));
            }
            Console.WriteLine("  ls chunk = 200 `ls` (timeout max(120 s, 2 s/NID))   get chunk = 40 NIDs (timeout max(120 s, 4 s/file))");
        }

        private static string Cell(double ms)
        {
            if (ms < 0) { return "n/a"; }
            if (ms >= 10000) { return (ms / 1000).ToString("0", CultureInfo.InvariantCulture) + "s"; }
            return ms.ToString("0", CultureInfo.InvariantCulture);
        }

        private static string Min(double minutes)
        {
            if (minutes >= 90) { return (minutes / 60).ToString("0.0", CultureInfo.InvariantCulture) + "h"; }
            return minutes.ToString("0.0", CultureInfo.InvariantCulture);
        }

        private static string Line(string[] cells)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < cells.Length; i++)
            {
                string c = cells[i] ?? "";
                int width = i == 0 ? 7 : 12;
                sb.Append(c.PadLeft(width)).Append(' ');
            }
            return sb.ToString();
        }
    }
}
