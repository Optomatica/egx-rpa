// =============================================================================
//  ClassifySessionCheck.cs - standalone check driver for RbaCore.ClassifySession
//  (the استعلام dialog session: the manual decisions جديد/سحب/رفض, the manual
//  «مسحوب» mark, the «رجوع» undo chain, the trail navigation) and
//  SheetSync.RestoreClientResult.
//
//  No test framework in this repo: compile the robot core plus this file into a
//  console exe and run it. Every scenario prints PASS/FAIL; exit code 1 on any FAIL.
//
//    csc /nologo /out:ClassifySessionCheck.exe Core\*.cs Tools\ClassifySessionCheck.cs ^
//        /r:System.dll /r:System.Core.dll /r:System.Security.dll /r:System.Drawing.dll ^
//        /r:System.Windows.Forms.dll /r:System.IO.Compression.dll ^
//        /r:System.IO.Compression.FileSystem.dll /r:System.Web.Extensions.dll
//    ClassifySessionCheck.exe   -> prints PASS/FAIL per scenario, exit code 1 on any FAIL
//
//  Uses only a temp folder — never the real inbox, cache, config, docs or state.
//  Every sheet assertion re-imports the CSV from disk (SheetSync.ImportClientSheet)
//  and compares cells with CsvUtil.Get — never the in-memory rows. A tracking.csv
//  fixture proves the classify session never touches it (the manual «مسحوب» is a
//  sheet-only fact). tracking.csv, EntryTest, purge and confirm paths are out of
//  scope here — only the session and the restore helper are exercised.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Text;
using RbaCore;

namespace RpaTools
{
    internal static class ClassifySessionCheck
    {
        private static int _failures;
        private static int _checks;

        private sealed class Lab
        {
            public string Dir;
            public string Sheet;
            public string Tracking;
            public string[] FixtureLines;
            public List<OrderedDictionary> Rows;
            public List<string> Logs; // "level|message"
            public ClassifySession Session;
        }

        private sealed class RowSpec
        {
            public int RowId;                  // 0 = no RowId cell
            public int N;                      // client number 1..n; 0 = empty NationalId cell
            public string StatusAr = "";
            public string StatusEn = "";
            public string Nin = "";
            public string Code12 = "";
            public string Reject = "";
            public string Notes = "";
            public string Stamp = "";
        }

        private static int Main(string[] argv)
        {
            string root = Path.Combine(Path.GetTempPath(), "rpa-classify-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Scenario_01_EmptySession(root);
                Scenario_02_SingleRowNew(root);
                Scenario_03_MarkPulledWithCode(root);
                Scenario_04_MarkPulledNoCode(root);
                Scenario_05_ThreeRowWalk(root);
                Scenario_06_EndStateUndoTipRule(root);
                Scenario_07_SnapshotFidelityEmpties(root);
                Scenario_08_SnapshotFidelityPreCodes(root);
                Scenario_09_FullChain(root);
                Scenario_10_NavigationOverSkipped(root);
                Scenario_11_ReDecideAfterUndo(root);
                Scenario_12_WrapJump(root);
                Scenario_13_TruncationKeepsDecisions(root);
                Scenario_14_ReDecideOverApplied(root);
                Scenario_15_RowIdScoping(root);
                Scenario_16_NoRowIdFallback(root);
                Scenario_17_HeaderGuarantee(root);
                Scenario_18_RestoreFailureKeepsState(root);
                Scenario_19_Guards(root);
                Scenario_20_LogFormats(root);
                Scenario_21_VocabularyAndTracking(root);
                Scenario_22_PartialWriteStatusFail(root);
                Scenario_23_SplitPairSnapshot(root);
            }
            catch (Exception ex)
            {
                Fail("unexpected exception: " + ex);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
            Console.WriteLine();
            Console.WriteLine(_failures == 0
                ? "ALL PASS (" + _checks + " checks)"
                : "FAILURES: " + _failures + " of " + _checks + " checks");
            return _failures == 0 ? 0 : 1;
        }

        // ---------------------------------------------------------------- helpers

        private static void Check(bool ok, string what)
        {
            _checks++;
            if (ok) { Console.WriteLine("  PASS  " + what); }
            else { _failures++; Console.WriteLine("  FAIL  " + what); }
        }

        private static void Fail(string what)
        {
            _failures++;
            Console.WriteLine("  FAIL  " + what);
        }

        private static string Nid(int n)
        {
            // 14 digits, like the real export — the session keys the undo on it.
            return "2900101" + n.ToString("000000") + "9";
        }

        private static string[] LabCols(bool withRowId, bool withResultCols)
        {
            List<string> cols = new List<string>();
            if (withRowId) { cols.Add("RowId"); }
            cols.Add("NationalId");
            cols.Add("Name");
            cols.Add("Mobile");
            cols.Add("Address");
            if (withResultCols)
            {
                for (int c = 0; c < SheetSync.ResultArabic.Length; c++) { cols.Add(SheetSync.ResultArabic[c]); }
                for (int c = 0; c < SheetSync.ResultEnglish.Length; c++) { cols.Add(SheetSync.ResultEnglish[c]); }
            }
            return cols.ToArray();
        }

        private static OrderedDictionary BuildRow(string[] cols, RowSpec s)
        {
            OrderedDictionary row = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < cols.Length; i++)
            {
                string col = cols[i];
                string v = "";
                if (col == "RowId") { v = s.RowId > 0 ? s.RowId.ToString() : ""; }
                else if (col == "NationalId") { v = s.N > 0 ? Nid(s.N) : ""; }
                else if (col == "Name") { v = "Client " + s.N; }
                else if (col == "Mobile") { v = "0100000000" + (s.N % 10); }
                else if (col == "Address") { v = "Street " + s.N + " Cairo"; }
                else if (col == SheetSync.ResultArabic[0]) { v = s.StatusAr; }
                else if (col == SheetSync.ResultEnglish[0]) { v = s.StatusEn; }
                else if (col == SheetSync.ResultArabic[1]) { v = s.Nin; }
                else if (col == SheetSync.ResultEnglish[1]) { v = s.Nin; }
                else if (col == SheetSync.ResultArabic[2]) { v = s.Code12; }
                else if (col == SheetSync.ResultEnglish[2]) { v = s.Code12; }
                else if (col == SheetSync.ResultArabic[3]) { v = s.Reject; }
                else if (col == SheetSync.ResultEnglish[3]) { v = s.Reject; }
                else if (col == SheetSync.ResultArabic[4]) { v = s.Notes; }
                else if (col == SheetSync.ResultEnglish[4]) { v = s.Notes; }
                else if (col == SheetSync.ResultArabic[5]) { v = s.Stamp; }
                else if (col == SheetSync.ResultEnglish[5]) { v = s.Stamp; }
                row.Add(col, v);
            }
            return row;
        }

        // Writes the fixture with CsvUtil.WriteCsv itself so the persisted shape
        // (BOM, header order, cell escaping) is exactly what the session sees.
        private static Lab NewLab(string root, string name, bool withRowId, bool withResultCols, params RowSpec[] specs)
        {
            Lab l = new Lab();
            l.Dir = Path.Combine(root, name);
            Directory.CreateDirectory(l.Dir);
            l.Sheet = Path.Combine(l.Dir, "customer_kyc.csv");
            l.Tracking = Path.Combine(l.Dir, "tracking.csv");
            l.Logs = new List<string>();
            string[] cols = LabCols(withRowId, withResultCols);
            List<OrderedDictionary> rows = new List<OrderedDictionary>();
            for (int i = 0; i < specs.Length; i++) { rows.Add(BuildRow(cols, specs[i])); }
            CsvUtil.WriteCsv(l.Sheet, cols, rows);
            l.FixtureLines = File.ReadAllLines(l.Sheet);
            // The dialog-open import: the session owns THIS list instance.
            l.Rows = CsvUtil.ReadCsv(l.Sheet);
            Action<string, string> log = delegate(string m, string lvl)
            {
                l.Logs.Add(lvl + "|" + m);
                Console.WriteLine("      [" + lvl + "] " + m);
            };
            l.Session = new ClassifySession(l.Sheet, l.Rows, log);
            return l;
        }

        // Simple RowSpec list: clients 1..n, plain empty result columns.
        private static RowSpec[] Plain(int n)
        {
            RowSpec[] specs = new RowSpec[n];
            for (int i = 0; i < n; i++)
            {
                RowSpec s = new RowSpec();
                s.N = i + 1;
                specs[i] = s;
            }
            return specs;
        }

        private static void SeedTracking(Lab l)
        {
            // tracking.csv belongs to robot pulls (EntryTest), never to the classify
            // dialog — the fixture proves the session leaves it byte-identical.
            StringBuilder sb = new StringBuilder();
            sb.Append("NationalId,Status,Codes,Updated\r\n");
            sb.Append(Nid(99) + ",PENDING,,\r\n");
            File.WriteAllText(l.Tracking, sb.ToString(), new UTF8Encoding(true));
        }

        private static byte[] BytesOf(string path)
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null) { return a == b; }
            if (a.Length != b.Length) { return false; }
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) { return false; }
            }
            return true;
        }

        // Every sheet assertion re-imports from disk through the same door the
        // dialog's caller uses.
        private static List<OrderedDictionary> Reimport(string path)
        {
            SheetImportResult imp = SheetSync.ImportClientSheet(path);
            return imp != null && imp.Rows != null ? imp.Rows : new List<OrderedDictionary>();
        }

        private static string Cell(List<OrderedDictionary> rows, int i, string ar, string en)
        {
            if (rows == null || i < 0 || i >= rows.Count) { return "<missing row " + i + ">"; }
            return CsvUtil.Get(rows[i], ar, en);
        }

        private static void CheckPair(List<OrderedDictionary> rows, int i, string ar, string en,
            string want, string what)
        {
            string got = Cell(rows, i, ar, en);
            Check(got == want, "row[" + i + "] " + what + " (" + ar + "/" + en + ") == «" + want + "»"
                + (got == want ? "" : " — got «" + got + "»"));
        }

        // The 12 result columns of one row, Arabic + English key each.
        private static void CheckResultRow(List<OrderedDictionary> rows, int i,
            string statusAr, string statusEn, string nin, string code12, string reject, string notes, string stamp)
        {
            CheckPair(rows, i, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], statusAr, "الحالة");
            CheckPair(rows, i, SheetSync.ResultArabic[1], SheetSync.ResultEnglish[1], nin, "الكود الموحد");
            CheckPair(rows, i, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], code12, "كود 12");
            CheckPair(rows, i, SheetSync.ResultArabic[3], SheetSync.ResultEnglish[3], reject, "سبب الرفض");
            CheckPair(rows, i, SheetSync.ResultArabic[4], SheetSync.ResultEnglish[4], notes, "ملاحظات");
            CheckPair(rows, i, SheetSync.ResultArabic[5], SheetSync.ResultEnglish[5], stamp, "آخر تحديث");
        }

        private static string LineOf(string path, int rowIndex)
        {
            string[] lines = File.ReadAllLines(path);
            return rowIndex + 1 < lines.Length ? lines[rowIndex + 1] : "<no line " + rowIndex + ">";
        }

        private static List<string> LogsOf(Lab l, string level)
        {
            List<string> outp = new List<string>();
            string prefix = level + "|";
            for (int i = 0; i < l.Logs.Count; i++)
            {
                if (l.Logs[i].StartsWith(prefix, StringComparison.Ordinal))
                {
                    outp.Add(l.Logs[i].Substring(prefix.Length));
                }
            }
            return outp;
        }

        private static void CheckLogLine(Lab l, string level, string want, string what)
        {
            List<string> ls = LogsOf(l, level);
            string got = ls.Count > 0 ? ls[ls.Count - 1] : "<no " + level + " line>";
            Check(ls.Count > 0 && ls[ls.Count - 1] == want, what + " — «" + want + "»"
                + (ls.Count > 0 && ls[ls.Count - 1] == want ? "" : " — got «" + got + "»"));
        }

        private static void CheckFileLine(Lab l, int rowIndex, string what)
        {
            string got = LineOf(l.Sheet, rowIndex);
            string want = rowIndex + 1 < l.FixtureLines.Length ? l.FixtureLines[rowIndex + 1] : "<no fixture line>";
            Check(got == want, what + " — raw line matches the fixture"
                + (got == want ? "" : " — got «" + got + "» want «" + want + "»"));
        }

        // ------------------------------------------------- 1. empty session

        private static void Scenario_01_EmptySession(string root)
        {
            Console.WriteLine("== 1. empty session: guards, MoveNext end, GoBack refusal, zero side effects ==");
            Lab l = new Lab();
            l.Dir = Path.Combine(root, "s01");
            Directory.CreateDirectory(l.Dir);
            l.Sheet = Path.Combine(l.Dir, "customer_kyc.csv");
            l.Logs = new List<string>();
            Action<string, string> log = delegate(string m, string lvl) { l.Logs.Add(lvl + "|" + m); };
            ClassifySession s = new ClassifySession(l.Sheet, new List<OrderedDictionary>(), log);

            Check(s.Index == -1, "Index == -1");
            Check(s.Trail != null && s.Trail.Count == 0, "Trail empty");
            Check(s.Position == -1, "Position == -1");
            Check(!s.CanGoBack, "CanGoBack == false");
            Check(!s.CanUndoCurrent, "CanUndoCurrent == false");
            Check(s.CountPending() == 0, "CountPending() == 0");
            Check(!s.Finished, "Finished == false");

            ClassifyResult mv = s.MoveNext();
            Check(mv.Ok && mv.End && mv.Index == -1, "MoveNext on empty → Ok=true End=true");
            Check(s.Finished, "Finished set after MoveNext on empty");

            ClassifyResult ad = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(!ad.Ok && ad.Note == "لا يوجد صفوف للتصنيف", "ApplyDecision with rows=0 → «لا يوجد صفوف للتصنيف»");
            Check(!ad.Decided && ad.Index == -1, "ApplyDecision with rows=0: no decision, no move");

            ClassifyResult gb = s.GoBack();
            Check(!gb.Ok && !gb.Undone && gb.Note == "لا يوجد ما يمكن التراجع عنه",
                "GoBack with nothing to undo → «لا يوجد ما يمكن التراجع عنه»");
            Check(s.Trail.Count == 0 && s.Position == -1 && s.Index == -1 && s.ClassifiedCount == 0,
                "refusal left zero side effects");
        }

        // ------------------------------------------------- 2. single-row NEW

        private static void Scenario_02_SingleRowNew(string root)
        {
            Console.WriteLine("== 2. single-row NEW: no-false-failure on the last row, sheet written ==");
            Lab l = NewLab(root, "s02", false, true, Plain(1));
            ClassifySession s = l.Session;
            Check(s.Index == 0 && s.Trail.Count == 1 && s.Trail[0] == 0, "row 0 shown");

            ClassifyResult r = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r.Ok, "Ok=true");
            Check(r.Decided, "Decided=true");
            Check(r.End, "End=true (decide on the only row is NOT a failure)");
            Check(!r.Wrapped, "Wrapped=false");
            Check(r.Index == 0, "Index stays 0");
            Check(r.Nid == Nid(1), "Nid carried");
            Check(s.ClassifiedCount == 1, "ClassifiedCount == 1");
            Check(s.Finished, "Finished == true");
            Check(s.SessionDecisionAt(0) == "NEW", "SessionDecisionAt(0) == NEW");

            List<OrderedDictionary> rows = Reimport(l.Sheet);
            Check(rows.Count == 1, "sheet still 1 row");
            CheckResultRow(rows, 0, "جديد", "NEW", "", "", "", "تصنيف يدوي", Cell(rows, 0, "آخر تحديث", "LastUpdated"));
            Check(Cell(rows, 0, "آخر تحديث", "LastUpdated").Length > 0, "آخر تحديث stamped");
            CheckLogLine(l, "OK", "classify " + Nid(1) + " → جديد", "log line");
        }

        // ------------------------------------------------- 3. مسحوب with a code

        private static void Scenario_03_MarkPulledWithCode(string root)
        {
            Console.WriteLine("== 3. MarkPulled with a typed code: robot-pulled shape, processed, undo → pending again ==");
            Lab l = NewLab(root, "s03", false, true, Plain(1));
            ClassifySession s = l.Session;
            string code = "555123";

            ClassifyResult r = s.MarkPulled(code, true);
            Check(r.Ok && r.Decided && r.End, "Ok/Decided/End");
            Check(s.ClassifiedCount == 1 && s.SessionDecisionAt(0) == "PULLED", "count 1, label PULLED");

            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], ClassifySession.PulledAr, "الحالة");
            CheckPair(rows, 0, SheetSync.ResultEnglish[0], SheetSync.ResultEnglish[0], ClassifySession.PulledEn, "Status");
            CheckPair(rows, 0, SheetSync.ResultArabic[4], SheetSync.ResultEnglish[4], "مسحوب يدويًا", "ملاحظات");
            CheckPair(rows, 0, SheetSync.ResultArabic[1], SheetSync.ResultEnglish[1], code, "الكود الموحد");
            CheckPair(rows, 0, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], code, "كود 12");
            CheckPair(rows, 0, SheetSync.ResultEnglish[1], SheetSync.ResultEnglish[1], code, "NIN");
            CheckPair(rows, 0, SheetSync.ResultEnglish[2], SheetSync.ResultEnglish[2], code, "CODE12");
            Check(Cell(rows, 0, "آخر تحديث", "LastUpdated").Length > 0, "آخر تحديث stamped");
            Check(SheetSync.IsAlreadyProcessed(rows[0]), "re-imported row passes IsAlreadyProcessed");
            int already;
            List<OrderedDictionary> keep = SheetSync.FilterUnprocessed(rows, out already);
            Check(keep.Count == 0 && already == 1, "FilterUnprocessed drops the مسحوب row (already=1)");
            CheckLogLine(l, "OK", "classify " + Nid(1) + " → " + ClassifySession.PulledAr + " CODE12=" + code, "log line");

            // «رجوع» right after the مسحوب: the row becomes pending again.
            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone && gb.Decision == "PULLED", "GoBack undoes the PULLED decision");
            rows = Reimport(l.Sheet);
            Check(!SheetSync.IsAlreadyProcessed(rows[0]), "undone row no longer processed");
            keep = SheetSync.FilterUnprocessed(rows, out already);
            Check(keep.Count == 1 && already == 0, "FilterUnprocessed keeps the undone row (pending again)");
            CheckPair(rows, 0, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], "", "CODE12 cleared by undo");
            Check(s.ClassifiedCount == 0, "count back to 0");
        }

        // ------------------------------------------------- 4. مسحوب with no code

        private static void Scenario_04_MarkPulledNoCode(string root)
        {
            Console.WriteLine("== 4. MarkPulled with empty code: no codes write, no CODE12 segment, processed ==");
            Lab l = NewLab(root, "s04", false, true, Plain(1));
            ClassifySession s = l.Session;

            ClassifyResult r = s.MarkPulled("", false);
            Check(r.Ok && r.Decided && r.End, "Ok/Decided/End");
            Check(s.SessionDecisionAt(0) == "PULLED", "label PULLED recorded");

            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], ClassifySession.PulledAr, "الحالة");
            CheckPair(rows, 0, SheetSync.ResultEnglish[0], SheetSync.ResultEnglish[0], ClassifySession.PulledEn, "Status");
            CheckPair(rows, 0, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], "", "كود 12 empty");
            CheckPair(rows, 0, SheetSync.ResultEnglish[2], SheetSync.ResultEnglish[2], "", "CODE12 empty");
            CheckPair(rows, 0, SheetSync.ResultEnglish[1], SheetSync.ResultEnglish[1], "", "NIN empty");
            int already;
            List<OrderedDictionary> keep = SheetSync.FilterUnprocessed(rows, out already);
            Check(keep.Count == 0 && already == 1, "row processed by the sheet status alone");

            List<string> okLines = LogsOf(l, "OK");
            string want = "classify " + Nid(1) + " → " + ClassifySession.PulledAr;
            Check(okLines.Count == 1 && okLines[0] == want, "log has no CODE12 segment: «" + want + "»");
            Check(okLines.Count == 0 || okLines[0].IndexOf("CODE12=", StringComparison.Ordinal) < 0,
                "no CODE12= in the log");
        }

        // ------------------------------------------------- 5. three-row walk

        private static void Scenario_05_ThreeRowWalk(string root)
        {
            Console.WriteLine("== 5. three-row walk: trail [0,1,2], End on the last with no trail append ==");
            Lab l = NewLab(root, "s05", false, true, Plain(3));
            ClassifySession s = l.Session;

            ClassifyResult r0 = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r0.Ok && !r0.End && r0.Index == 1, "decide row 0 → move to 1, End=false");
            ClassifyResult r1 = s.ApplyDecision(OperatorDecision.PullAr, OperatorDecision.PullEn, "PULL", "", false, "");
            Check(r1.Ok && !r1.End && r1.Index == 2, "decide row 1 → move to 2, End=false");

            Check(s.Trail.Count == 3 && s.Trail[2] == 2, "trail [0,1,2] before the last decide");
            ClassifyResult r2 = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r2.Ok && r2.End && !r2.Wrapped, "last decide reports End=true, Wrapped=false");
            Check(s.Trail.Count == 3 && s.Trail[0] == 0 && s.Trail[1] == 1 && s.Trail[2] == 2, "Trail == [0,1,2] (no append at End)");
            Check(s.Position == 2 && s.Index == 2, "Position 2 / Index 2");
            Check(s.ClassifiedCount == 3, "ClassifiedCount == 3");
            Check(s.CountPending() == 0, "CountPending() == 0");
            Check(s.Finished, "Finished == true");
            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckPair(rows, 1, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], OperatorDecision.PullAr, "row1 got سحب");
            CheckPair(rows, 1, SheetSync.ResultArabic[4], SheetSync.ResultEnglish[4], "تصنيف يدوي", "row1 ملاحظات");
        }

        // ------------------------------------------------- 6. end-state undo (tip rule)

        private static void Scenario_06_EndStateUndoTipRule(string root)
        {
            Console.WriteLine("== 6. end-state undo: the tip's decision undone IN PLACE, original stamp restored ==");
            RowSpec coded = new RowSpec();
            coded.N = 3;
            coded.StatusAr = "مكوّد";
            coded.StatusEn = "CODED";
            coded.Stamp = "2019-03-03 08:30:00";
            Lab l = NewLab(root, "s06", false, true, Plain(2)[0], Plain(2)[1], coded);
            ClassifySession s = l.Session;

            s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            s.ApplyDecision(OperatorDecision.PullAr, OperatorDecision.PullEn, "PULL", "", false, "");
            ClassifyResult r2 = s.ApplyDecision(OperatorDecision.RejectedAr, OperatorDecision.RejectedEn,
                "REJECTED", "", false, "موقوف");
            Check(r2.Ok && r2.End && s.Position == s.Trail.Count - 1, "walked to the end state (tip = row 2)");
            Check(s.ClassifiedCount == 3 && s.CanUndoCurrent, "count 3, CanUndoCurrent at the tip");

            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckPair(rows, 2, SheetSync.ResultArabic[3], SheetSync.ResultEnglish[3], "موقوف", "سبب الرفض filled via the رفض: prefix");
            string decidedStamp = Cell(rows, 2, "آخر تحديث", "LastUpdated");
            Check(decidedStamp != "2019-03-03 08:30:00", "decide re-stamped آخر تحديث (≠ fixture)");

            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone, "GoBack Ok/Undone");
            Check(gb.Decision == "REJECTED" && gb.Nid == Nid(3), "undone label REJECTED, nid carried");
            Check(gb.Index == 2 && s.Position == 2 && s.Index == 2, "Position/Index UNCHANGED (in-place tip undo)");
            Check(s.ClassifiedCount == 2, "count 3 → 2");
            Check(!s.Finished, "Finished cleared");
            Check(s.SessionDecisionAt(2) == "", "decision cleared");

            rows = Reimport(l.Sheet);
            CheckResultRow(rows, 2, "مكوّد", "CODED", "", "", "", "", "2019-03-03 08:30:00");
            // Each column keeps its OWN pre-session value: the English Status cell
            // restores CODED, not the Arabic «مكوّد» (per-column snapshot).
            CheckPair(rows, 2, "Status", "Status", "CODED", "Status restored to its own value (per-column snapshot)");
            CheckPair(rows, 2, "الحالة", "الحالة", "مكوّد", "الحالة restored to its own value");
            Check(Cell(rows, 2, "آخر تحديث", "LastUpdated") == "2019-03-03 08:30:00",
                "آخر تحديث restored to the ORIGINAL fixture value (not re-stamped)");
            CheckFileLine(l, 2, "row 2 restored to its exact fixture line");
            CheckLogLine(l, "OK", "classify-undo " + Nid(3) + " ← مكوّد (undone REJECTED)",
                "undo log carries the non-empty prev (snapshot الحالة)");
        }

        // ------------------------------------------------- 7. snapshot fidelity incl. empties

        private static void Scenario_07_SnapshotFidelityEmpties(string root)
        {
            Console.WriteLine("== 7. snapshot fidelity: a never-decided row restores to ALL-EMPTY result cells on disk ==");
            Lab l = NewLab(root, "s07", false, true, Plain(3));
            ClassifySession s = l.Session;

            ClassifyResult r = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r.Ok && r.Index == 1, "decide row 0 → Index 1");
            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone && gb.Decision == "NEW" && gb.Index == 0,
                "GoBack reaches Trail[0] and undoes row 0");

            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], "", "الحالة empty");
            CheckPair(rows, 0, SheetSync.ResultEnglish[0], SheetSync.ResultEnglish[0], "", "Status empty");
            CheckPair(rows, 0, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], "", "كود 12 empty");
            CheckPair(rows, 0, SheetSync.ResultArabic[5], SheetSync.ResultEnglish[5], "", "آخر تحديث empty");
            CheckPair(rows, 0, SheetSync.ResultArabic[4], SheetSync.ResultEnglish[4], "", "ملاحظات empty");
            // The empties really reached the file: the raw line equals the fixture line
            // (a skipped-empty restore would have left الحالة=جديد in place).
            CheckFileLine(l, 0, "row 0 restored to the exact pre-session bytes (empties written, not skipped)");
            Check(s.ClassifiedCount == 0 && s.SessionDecisionAt(0) == "", "count 0, decision cleared");
        }

        // ------------------------------------------------- 8. snapshot fidelity incl. codes

        private static void Scenario_08_SnapshotFidelityPreCodes(string root)
        {
            Console.WriteLine("== 8. snapshot fidelity: CODE12=111 pre-seeded, مسحوب 222, undo restores 111 ==");
            RowSpec seeded = new RowSpec();
            seeded.N = 3;
            seeded.Nin = "111";
            seeded.Code12 = "111";
            Lab l = NewLab(root, "s08", false, true, Plain(2)[0], Plain(2)[1], seeded);
            ClassifySession s = l.Session;

            s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            ClassifyResult r = s.MarkPulled("222", true);
            Check(r.Ok && r.End && s.ClassifiedCount == 3, "walked + مسحوب row 3 with 222");

            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckPair(rows, 2, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], "222", "CODE12 now 222");
            Check(CsvUtil.Get(l.Rows[2], "CODE12", "كود 12") == "222", "in-memory row mirrored with 222");

            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone && gb.Decision == "PULLED", "tip undo of the مسحوب");
            rows = Reimport(l.Sheet);
            CheckPair(rows, 2, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], "111", "CODE12 restored to the ORIGINAL 111");
            CheckPair(rows, 2, SheetSync.ResultEnglish[2], SheetSync.ResultEnglish[2], "111", "كود 12 restored");
            CheckPair(rows, 2, SheetSync.ResultEnglish[1], SheetSync.ResultEnglish[1], "111", "NIN restored");
            CheckPair(rows, 2, SheetSync.ResultArabic[1], SheetSync.ResultArabic[1], "111", "الكود الموحد restored");
            CheckPair(rows, 2, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], "", "الحالة cleared");
            CheckPair(rows, 2, SheetSync.ResultArabic[4], SheetSync.ResultEnglish[4], "", "ملاحظات cleared");
            CheckPair(rows, 2, SheetSync.ResultArabic[5], SheetSync.ResultEnglish[5], "", "آخر تحديث cleared");
            Check(CsvUtil.Get(l.Rows[2], "CODE12", "كود 12") == "111", "in-memory row re-mirrored from the snapshot");
            Check(s.ClassifiedCount == 2, "count 2");
        }

        // ------------------------------------------------- 9. full chain

        private static void Scenario_09_FullChain(string root)
        {
            Console.WriteLine("== 9. full chain: 5 decisions then 5 undo hits exactly 0, every row = fixture ==");
            RowSpec stamped = new RowSpec();
            stamped.N = 2;
            stamped.Stamp = "2020-01-01 09:00:00";
            RowSpec seeded = new RowSpec();
            seeded.N = 3;
            seeded.Nin = "111";
            seeded.Code12 = "111";
            Lab l = NewLab(root, "s09", false, true, Plain(1)[0], stamped, seeded, Plain(5)[3], Plain(5)[4]);
            ClassifySession s = l.Session;

            s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            s.ApplyDecision(OperatorDecision.RejectedAr, OperatorDecision.RejectedEn, "REJECTED", "", false, "موقوف");
            s.MarkPulled("222", true);
            s.ApplyDecision(OperatorDecision.PullAr, OperatorDecision.PullEn, "PULL", "", false, "");
            ClassifyResult r4 = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r4.Ok && r4.End && s.ClassifiedCount == 5 && s.Trail.Count == 5, "5 decisions, count 5");

            ClassifyResult gb = s.GoBack(); // tip-undo row 4 (NEW)
            Check(gb.Ok && gb.Undone && gb.Decision == "NEW" && s.ClassifiedCount == 4, "undo #1 (row 4) count 4");
            gb = s.GoBack(); // Trail[3] = row 3 (PULL)
            Check(gb.Ok && gb.Undone && gb.Decision == "PULL" && s.ClassifiedCount == 3, "undo #2 (row 3) count 3");
            gb = s.GoBack(); // Trail[2] = row 2 (PULLED)
            Check(gb.Ok && gb.Undone && gb.Decision == "PULLED" && s.ClassifiedCount == 2, "undo #3 (row 2) count 2");
            gb = s.GoBack(); // Trail[1] = row 1 (REJECTED)
            Check(gb.Ok && gb.Undone && gb.Decision == "REJECTED" && s.ClassifiedCount == 1, "undo #4 (row 1) count 1");
            gb = s.GoBack(); // Trail[0] = row 0 (NEW)
            Check(gb.Ok && gb.Undone && gb.Decision == "NEW" && s.ClassifiedCount == 0, "undo #5 (row 0) count 0");
            Check(!s.CanGoBack && !s.CanUndoCurrent, "CanGoBack / CanUndoCurrent both false at the start");
            gb = s.GoBack();
            Check(!gb.Ok && !gb.Undone && gb.Note == "لا يوجد ما يمكن التراجع عنه", "one more GoBack → refusal");

            List<OrderedDictionary> rows = Reimport(l.Sheet);
            Check(rows.Count == 5, "sheet still 5 rows");
            CheckResultRow(rows, 0, "", "", "", "", "", "", "");
            CheckResultRow(rows, 1, "", "", "", "", "", "", "2020-01-01 09:00:00");
            CheckResultRow(rows, 2, "", "", "111", "111", "", "", "");
            CheckResultRow(rows, 3, "", "", "", "", "", "", "");
            CheckResultRow(rows, 4, "", "", "", "", "", "", "");
            CheckPair(rows, 1, SheetSync.ResultArabic[5], SheetSync.ResultEnglish[5], "2020-01-01 09:00:00",
                "row 1 keeps its pre-session stamp");
            CheckFileLine(l, 0, "row 0 line = fixture");
            CheckFileLine(l, 1, "row 1 line = fixture");
            CheckFileLine(l, 2, "row 2 line = fixture");
            CheckFileLine(l, 3, "row 3 line = fixture");
            CheckFileLine(l, 4, "row 4 line = fixture");
            Check(s.CountPending() == 5, "all 5 rows pending again");
            int already;
            List<OrderedDictionary> keep = SheetSync.FilterUnprocessed(rows, out already);
            Check(keep.Count == 5 && already == 0, "FilterUnprocessed keeps all 5 undone rows");
            for (int i = 0; i < 5; i++)
            {
                Check(s.SessionDecisionAt(i) == "", "SessionDecisionAt(" + i + ") cleared");
            }
        }

        // ------------------------------------------------- 10. navigation over a skipped row

        private static void Scenario_10_NavigationOverSkipped(string root)
        {
            Console.WriteLine("== 10. GoBack over a skipped row: plain navigation, no sheet write, INFO log ==");
            Lab l = NewLab(root, "s10", false, true, Plain(3));
            ClassifySession s = l.Session;

            s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            s.MoveNext(); // skip row 1
            ClassifyResult r = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r.Wrapped && r.Index == 1 && s.Position == 3, "decide row 2 wraps to the pending row 1");

            ClassifyResult gb1 = s.GoBack(); // target Trail[2] = row 2 (decided) → undo
            Check(gb1.Ok && gb1.Undone && gb1.Decision == "NEW" && gb1.Index == 2 && s.Position == 2,
                "GoBack reaches Trail[2] and undoes row 2 (count 1)");
            Check(s.ClassifiedCount == 1, "count 1 after the undo");

            // Non-tip position whose shown row has no decision → plain navigation.
            Check(s.Position != s.Trail.Count - 1 && s.SessionDecisionAt(s.Index) == "",
                "precondition: non-tip position, shown row carries no decision");
            byte[] before = BytesOf(l.Sheet);
            int logsBefore = l.Logs.Count;
            ClassifyResult gb2 = s.GoBack(); // target Trail[1] = row 1, no decision → navigation
            Check(gb2.Ok && !gb2.Undone && gb2.Decision == "", "Undone=false, Decision=\"\" (navigation, not undo)");
            Check(gb2.Index == 1 && s.Position == 1, "moved to Trail[Position-1] = row 1");
            Check(gb2.Nid == Nid(2), "Nid = the revisited row's nid");
            Check(s.ClassifiedCount == 1, "count unchanged");
            Check(SameBytes(before, BytesOf(l.Sheet)), "no sheet write (bytes identical)");
            Check(LogsOf(l, "OK").Count == 3, "exactly three OK writes: classify rows 0+2, undo row 2");
            Check(LogsOf(l, "OK")[2].IndexOf("(undone NEW)", StringComparison.Ordinal) > 0,
                "the undo (not the navigation) carries the (undone …) suffix");
            List<string> info = LogsOf(l, "INFO");
            string wantNav = "classify-undo " + Nid(2) + " ← (بلا قرار)";
            Check(info.Count == 1 && info[0] == wantNav, "INFO log exactly «" + wantNav + "»");
            Check(info.Count == 0 || info[0].IndexOf("(undone", StringComparison.Ordinal) < 0,
                "navigation log carries no (undone …) suffix");
            Check(l.Logs.Count == logsBefore + 1, "exactly one log line added by the navigation");
        }

        // ------------------------------------------------- 11. re-decision after undo

        private static void Scenario_11_ReDecideAfterUndo(string root)
        {
            Console.WriteLine("== 11. re-decision after undo: single increment, fresh snapshot of the restored row ==");
            Lab l = NewLab(root, "s11", false, true, Plain(1));
            ClassifySession s = l.Session;

            s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone && s.ClassifiedCount == 0, "undo → count 0");

            ClassifyResult re = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(re.Ok && re.Decided, "re-decide ok");
            Check(s.ClassifiedCount == 1, "count back to exactly 1 (single increment)");
            Check(s.SessionDecisionAt(0) == "NEW", "label recorded");
            gb = s.GoBack();
            Check(gb.Ok && gb.Undone && s.ClassifiedCount == 0, "second GoBack undoes it again");
            CheckFileLine(l, 0, "second undo restores the SAME pre-session values (snapshot of the restored row)");
            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckResultRow(rows, 0, "", "", "", "", "", "", "");

            // label replacement on a re-decision
            ClassifyResult rj = s.ApplyDecision(OperatorDecision.RejectedAr, OperatorDecision.RejectedEn,
                "REJECTED", "", false, "بطاقة منتهية");
            Check(rj.Ok && s.ClassifiedCount == 1 && s.SessionDecisionAt(0) == "REJECTED", "label replaced with REJECTED, count 1");
            rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[3], SheetSync.ResultEnglish[3], "بطاقة منتهية", "سبب الرفض written");
            gb = s.GoBack();
            Check(gb.Ok && gb.Undone && s.ClassifiedCount == 0, "undo of the replaced decision");
            rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[3], SheetSync.ResultEnglish[3], "", "سبب الرفض cleared");
            CheckFileLine(l, 0, "row back to the fixture line");
        }

        // ------------------------------------------------- 12. wrap jump

        private static void Scenario_12_WrapJump(string root)
        {
            Console.WriteLine("== 12. wrap jump: decide 0, skip 1, decide 2 → Wrapped=true Index=1; رجوع after a forward move onto an OLDER decision ==");
            Lab l = NewLab(root, "s12", false, true, Plain(3));
            ClassifySession s = l.Session;

            s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            s.MoveNext(); // skip row 1
            ClassifyResult r2 = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r2.Wrapped, "Wrapped=true (jump back to the first pending row)");
            Check(r2.Index == 1, "Index jumped to 1");
            Check(r2.Nid == Nid(3), "result Nid = the decided row (row 2), not the jumped-to row");
            Check(s.Trail.Count == 4 && s.Trail[2] == 2 && s.Trail[3] == 1, "Trail ends […, 2, 1]");
            Check(s.Position == 3, "Position = 3");
            Check(s.ClassifiedCount == 2, "count 2");

            ClassifyResult r1 = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r1.Ok && !r1.End && !r1.Wrapped && r1.Index == 2, "deciding the jumped row advances to 2");
            Check(s.ClassifiedCount == 3 && s.Trail.Count == 5 && s.Trail[4] == 2, "count 3, trail […, 2, 1, 2]");

            // On row 2 again, which carries an OLDER decision — not the most recent
            // event: the operator just decided row 1 and the form moved on. رجوع must
            // return to the PREVIOUS RECORD (row 1) and undo THAT decision; the older
            // decision on the shown row stays applied.
            Check(!s.CanUndoCurrent, "no in-place candidate: the shown row's decision predates the last move");
            ClassifyResult gb1 = s.GoBack(); // target Trail[3] = row 1 (just decided)
            Check(gb1.Ok && gb1.Undone && gb1.Decision == "NEW", "رجوع undoes the decision just made on row 1");
            Check(gb1.Index == 1 && s.Position == 3 && s.Index == 1, "moved back to Trail[3] (row 1)");
            Check(s.ClassifiedCount == 2, "count 3 → 2");
            Check(s.SessionDecisionAt(2) == "NEW", "row 2's older decision still applied");
            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckResultRow(rows, 1, "", "", "", "", "", "", "");
            CheckPair(rows, 2, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], OperatorDecision.NewAr,
                "row 2 keeps its older decision on the sheet");
            ClassifyResult gb2 = s.GoBack(); // Trail[2] = row 2 → its older decision is undone next
            Check(gb2.Ok && gb2.Undone && gb2.Decision == "NEW", "the older decision on row 2 is undoable next");
            Check(gb2.Index == 2 && s.Position == 2, "Position moved to Trail[2]");
            Check(s.ClassifiedCount == 1, "count 1");
            ClassifyResult gb3 = s.GoBack(); // Trail[1] = row 1 (skipped earlier) → navigation
            Check(gb3.Ok && !gb3.Undone && gb3.Index == 1 && s.Position == 1, "navigation over the skipped row 1");
            Check(s.ClassifiedCount == 1, "count unchanged by the navigation");
            ClassifyResult gb4 = s.GoBack(); // Trail[0] = row 0 → undo
            Check(gb4.Ok && gb4.Undone && gb4.Index == 0 && s.Position == 0 && s.ClassifiedCount == 0,
                "undo row 0 → count 0");
            Check(!s.GoBack().Ok, "refusal at the start of the trail");
            rows = Reimport(l.Sheet);
            CheckResultRow(rows, 0, "", "", "", "", "", "", "");
            CheckResultRow(rows, 2, "", "", "", "", "", "", "");
        }

        // ------------------------------------------------- 13. truncation keeps applied decisions

        private static void Scenario_13_TruncationKeepsDecisions(string root)
        {
            Console.WriteLine("== 13. truncation: dropped trail entries leave decisions applied and counted ==");
            Lab l = NewLab(root, "s13", false, true, Plain(3));
            ClassifySession s = l.Session;

            s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            s.MoveNext(); // skip row 1
            ClassifyResult r2 = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r2.Wrapped && s.Trail.Count == 4 && s.Trail[3] == 1, "wrapped trail [0,1,2,1]");
            Check(s.ClassifiedCount == 2, "count 2 (rows 0 and 2 decided)");

            ClassifyResult mv = s.MoveNext(); // skip the revisited row 1 again
            Check(mv.Ok && !mv.End && mv.Index == 2, "skip → back on row 2");
            Check(s.Trail.Count == 5 && s.Trail[3] == 1 && s.Trail[4] == 2, "trail grew to […, 2, 1, 2]");
            Check(s.ClassifiedCount == 2, "count exact: 2 (never double-counted)");
            Check(s.SessionDecisionAt(0) == "NEW" && s.SessionDecisionAt(2) == "NEW" && s.SessionDecisionAt(1) == "",
                "decisions on trail entries stay applied; the skipped row carries none");

            // The last event was a SKIP from row 1 onto row 2: رجوع returns to the
            // previous record (row 1, no decision → navigation); row 2's decision is
            // the next undo after that.
            Check(!s.CanUndoCurrent, "no in-place candidate after the skip");
            ClassifyResult gb1 = s.GoBack(); // Trail[3] = row 1, no decision → navigation
            Check(gb1.Ok && !gb1.Undone && gb1.Index == 1 && s.Position == 3 && s.ClassifiedCount == 2,
                "navigation over row 1 (count still 2)");
            ClassifyResult gb2 = s.GoBack(); // Trail[2] = row 2 → decision → undo
            Check(gb2.Ok && gb2.Undone && gb2.Index == 2 && s.Position == 2 && s.ClassifiedCount == 1,
                "the surviving decision on row 2 undone → count 1");
            ClassifyResult gb3 = s.GoBack(); // Trail[1] = row 1 → navigation
            Check(gb3.Ok && !gb3.Undone && gb3.Index == 1 && s.ClassifiedCount == 1, "navigation over row 1 (count 1)");
            ClassifyResult gb4 = s.GoBack(); // Trail[0] = row 0 → undo
            Check(gb4.Ok && gb4.Undone && gb4.Index == 0 && s.Position == 0 && s.ClassifiedCount == 0,
                "last undo → count 0 (never negative)");
            ClassifyResult gb5 = s.GoBack();
            Check(!gb5.Ok, "final refusal");

            // The truncate branch itself: back over decided rows then forward again —
            // the redo tail is dropped while the decision stays counted.
            Lab t = NewLab(root, "s13b", false, true, Plain(3));
            ClassifySession ts = t.Session;
            ts.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            ts.MoveNext(); // skip row 1
            ClassifyResult wrap = ts.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(wrap.Wrapped && ts.Trail.Count == 4 && ts.Position == 3 && ts.ClassifiedCount == 2,
                "trail [0,1,2,1], count 2");
            Check(ts.GoBack().Undone && ts.ClassifiedCount == 1 && ts.Index == 2,
                "GoBack undoes Trail[2] = row 2 → count 1");
            Check(ts.GoBack().Undone == false && ts.Position == 1, "navigation over row 1 → position 1, trail [0,1,2,1]");
            Check(ts.Trail.Count == 4, "redo tail still present before the forward move");
            ClassifyResult tmv = ts.MoveNext(); // truncates the redo tail, then re-appends row 2
            Check(tmv.Ok && tmv.Index == 2 && ts.Trail.Count == 3 && ts.Trail[2] == 2,
                "forward move TRUNCATED the tail: trail 4 → 3 entries [0,1,2]");
            Check(ts.ClassifiedCount == 1 && ts.SessionDecisionAt(0) == "NEW",
                "the surviving decision (row 0) is still counted after the truncation");
            Check(ts.SessionDecisionAt(2) == "", "the undone row carries no decision");
            ClassifyResult tr2 = ts.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(tr2.Wrapped && tr2.Index == 1 && ts.ClassifiedCount == 2,
                "decide row 2 → wraps to row 1, count 2");
            Check(ts.GoBack().Undone && ts.ClassifiedCount == 1, "target-undo row 2 → 1");
            Check(ts.GoBack().Undone == false, "navigation over row 1");
            Check(ts.GoBack().Undone && ts.ClassifiedCount == 0, "undo row 0 → 0");
            Check(!ts.GoBack().Ok, "refusal at the start");
        }

        // ------------------------------------------------- 14. re-decide over an applied decision

        private static void Scenario_14_ReDecideOverApplied(string root)
        {
            Console.WriteLine("== 14. re-decide over a still-applied decision: no double count, ORIGINAL snapshot kept ==");
            Lab l = NewLab(root, "s14", false, true, Plain(1));
            ClassifySession s = l.Session;

            ClassifyResult r1 = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r1.Ok && r1.End && s.ClassifiedCount == 1, "first decide (count 1)");

            ClassifyResult r2 = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r2.Ok && r2.Decided && s.ClassifiedCount == 1, "re-decide over the applied decision: count UNCHANGED (no double)");
            Check(s.SessionDecisionAt(0) == "NEW", "label still recorded");

            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone && s.ClassifiedCount == 0, "undo clears it once");
            CheckFileLine(l, 0, "undo restored the ORIGINAL snapshot (pre-session), not the re-decided state");
            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], "", "الحالة empty (original, not NEW)");
        }

        // ------------------------------------------------- 15. RowId scoping (twin row)

        private static void Scenario_15_RowIdScoping(string root)
        {
            Console.WriteLine("== 15. RowId scoping: an appended same-NID twin is never touched by the restore ==");
            RowSpec twin = new RowSpec();
            twin.RowId = 99;
            twin.N = 1; // same NID as row 0
            twin.StatusAr = "مكوّد";
            twin.StatusEn = "CODED";
            twin.Code12 = "999";
            twin.Nin = "999";
            Lab l = NewLab(root, "s15", true, true, Plain(1)[0], twin);
            // RowId on row 0:
            l.Rows[0]["RowId"] = "7";
            // rewrite the fixture so the session's in-memory row and the file agree
            string[] cols = LabCols(true, true);
            CsvUtil.WriteCsv(l.Sheet, cols, l.Rows);
            l.FixtureLines = File.ReadAllLines(l.Sheet);
            l.Rows = CsvUtil.ReadCsv(l.Sheet);
            l.Session = new ClassifySession(l.Sheet, l.Rows, LogSink(l));
            ClassifySession s = l.Session;
            Check(CsvUtil.Get(l.Rows[0], "RowId", "") == "7" && CsvUtil.Get(l.Rows[1], "RowId", "") == "99",
                "fixture: RowId 7 session row + RowId 99 twin, same NID");

            ClassifyResult r = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r.Ok && r.Decided, "decide row 0");
            List<OrderedDictionary> rows = Reimport(l.Sheet);
            Check(CsvUtil.Get(rows[1], "CODE12", "كود 12") == "999", "twin CODE12 still 999 right after the decide");
            Check(CsvUtil.Get(rows[1], "الحالة", "Status").Length > 0,
                "twin الحالة was written by the DECIDE (pre-existing WriteClientStatus match-all semantics)");

            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone && gb.Decision == "NEW", "undo of the session row");
            rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], "", "session row الحالة restored");
            CheckPair(rows, 0, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], "", "session row CODE12 restored");
            Check(CsvUtil.Get(rows[1], "RowId", "") == "99", "twin RowId untouched");
            Check(CsvUtil.Get(rows[1], "CODE12", "كود 12") == "999", "twin CODE12 still 999 after the undo (restore is RowId-scoped)");
            Check(CsvUtil.Get(rows[1], "NIN", "NIN") == "999", "twin NIN untouched");
            Check(CsvUtil.Get(rows[1], "الحالة", "Status") == "جديد",
                "twin keeps the decide-time status (restore never touched the twin)");
            CheckFileLine(l, 0, "session row restored byte-exact");
            Check(s.ClassifiedCount == 0, "count 0");
            CheckLogLine(l, "OK", "classify-undo " + Nid(1) + " ← (بلا قرار) (undone NEW)", "undo log");
        }

        // ------------------------------------------------- 16. no-RowId fallback

        private static void Scenario_16_NoRowIdFallback(string root)
        {
            Console.WriteLine("== 16. no-RowId fallback: restore matches by SameNationalId, stamp restored ==");
            RowSpec stamped = new RowSpec();
            stamped.N = 1;
            stamped.Stamp = "2021-05-05 10:00:00";
            Lab l = NewLab(root, "s16", false, true, stamped, Plain(2)[1]);
            ClassifySession s = l.Session;

            ClassifyResult r = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r.Ok, "decide row 0 (RowKey = N:<nid>, no RowId in the fixture)");
            List<OrderedDictionary> rows = Reimport(l.Sheet);
            Check(Cell(rows, 0, "آخر تحديث", "LastUpdated") != "2021-05-05 10:00:00", "decide re-stamped row 0");

            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone, "undo matched the row without a RowId");
            rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], "", "الحالة restored");
            CheckPair(rows, 0, SheetSync.ResultArabic[5], SheetSync.ResultEnglish[5], "2021-05-05 10:00:00",
                "آخر تحديث restored to the pre-session value via the SameNationalId fallback");
            CheckFileLine(l, 1, "row 1 untouched");
        }

        // ------------------------------------------------- 17. CSV header guarantee

        private static void Scenario_17_HeaderGuarantee(string root)
        {
            Console.WriteLine("== 17. header guarantee: a fixture without result columns persists all 12 after a restore ==");
            Lab l = NewLab(root, "s17", false, false, Plain(2));
            ClassifySession s = l.Session;
            Check(l.FixtureLines[0] == "NationalId,Name,Mobile,Address", "fixture header has no result columns");

            ClassifyResult r = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r.Ok, "decide row 0");
            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone, "undo row 0");

            string[] heads = CsvUtil.ParseLine(File.ReadAllLines(l.Sheet)[0]);
            int found = 0;
            for (int c = 0; c < SheetSync.ResultArabic.Length; c++)
            {
                bool there = false;
                for (int h = 0; h < heads.Length; h++)
                {
                    if (heads[h] == SheetSync.ResultArabic[c]) { there = true; }
                }
                if (there) { found++; }
                Check(there, "persisted header contains «" + SheetSync.ResultArabic[c] + "»");
            }
            for (int c = 0; c < SheetSync.ResultEnglish.Length; c++)
            {
                bool there = false;
                for (int h = 0; h < heads.Length; h++)
                {
                    if (heads[h] == SheetSync.ResultEnglish[c]) { there = true; }
                }
                if (there) { found++; }
                Check(there, "persisted header contains «" + SheetSync.ResultEnglish[c] + "»");
            }
            Check(found == 12, "all 12 result columns in the header");

            string line = LineOf(l.Sheet, 0);
            string[] cells = CsvUtil.ParseLine(line);
            Check(cells.Length == 16, "restored row carries 16 cells (4 export + 12 result)");
            bool empties = true;
            for (int c = 4; c < cells.Length; c++)
            {
                if (cells[c].Length > 0) { empties = false; }
            }
            Check(empties, "the restored (empty) values are present in the file text — written, not skipped");
            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], "", "الحالة empty on re-import");
            CheckPair(rows, 0, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], "", "CODE12 empty on re-import");
            CheckPair(rows, 0, SheetSync.ResultArabic[5], SheetSync.ResultEnglish[5], "", "آخر تحديث empty on re-import");

            // The decide above already persisted the result columns through
            // WriteClientStatusLocked, so the undo never sees the bare sheet. Exercise
            // EnsureResultColumns inside RestoreClientResult itself: call the helper
            // directly on a fresh bare fixture and demand the 12-column header.
            Lab b = NewLab(root, "s17b", false, false, Plain(1));
            Check(b.FixtureLines[0] == "NationalId,Name,Mobile,Address", "bare fixture header (no result columns)");
            OrderedDictionary snap = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
            for (int c = 0; c < SheetSync.ResultArabic.Length; c++) { snap.Add(SheetSync.ResultArabic[c], ""); }
            for (int c = 0; c < SheetSync.ResultEnglish.Length; c++) { snap.Add(SheetSync.ResultEnglish[c], ""); }
            snap[SheetSync.ResultArabic[0]] = "مكوّد";
            snap[SheetSync.ResultEnglish[5]] = "2020-01-01 10:00:00";
            SheetUpdateResult rr = SheetSync.RestoreClientResult(b.Sheet, Nid(1), "N:" + Nid(1), snap);
            Check(rr != null && rr.Updated == 1 && rr.Unmatched == 0, "direct restore matched the single bare row");
            string[] bareHeads = CsvUtil.ParseLine(File.ReadAllLines(b.Sheet)[0]);
            int bareFound = 0;
            for (int c = 0; c < SheetSync.ResultArabic.Length; c++)
            {
                bool there = false;
                for (int h = 0; h < bareHeads.Length; h++) { if (bareHeads[h] == SheetSync.ResultArabic[c]) { there = true; } }
                if (there) { bareFound++; }
            }
            for (int c = 0; c < SheetSync.ResultEnglish.Length; c++)
            {
                bool there = false;
                for (int h = 0; h < bareHeads.Length; h++) { if (bareHeads[h] == SheetSync.ResultEnglish[c]) { there = true; } }
                if (there) { bareFound++; }
            }
            Check(bareFound == 12, "the restore ALONE persisted all 12 result columns into the bare header");
            List<OrderedDictionary> brows = Reimport(b.Sheet);
            CheckPair(brows, 0, SheetSync.ResultArabic[0], SheetSync.ResultArabic[0], "مكوّد", "الحالة written by the direct restore");
            CheckPair(brows, 0, SheetSync.ResultEnglish[5], SheetSync.ResultEnglish[5], "2020-01-01 10:00:00", "LastUpdated written by the direct restore");
            CheckPair(brows, 0, SheetSync.ResultEnglish[0], SheetSync.ResultEnglish[0], "", "Status empty (snapshot empties written, not skipped)");
            CheckPair(brows, 0, SheetSync.ResultArabic[2], SheetSync.ResultArabic[2], "", "كود 12 empty");
            string bareLine = LineOf(b.Sheet, 0);
            Check(bareLine.IndexOf("مكوّد", StringComparison.Ordinal) >= 0 &&
                  bareLine.IndexOf("2020-01-01 10:00:00", StringComparison.Ordinal) >= 0,
                "the restored values are present in the raw file text");
            Check(CsvUtil.ParseLine(bareLine).Length == 16, "restored bare row carries 16 cells (4 export + 12 result)");
        }

        // ------------------------------------------------- 18. restore failure keeps state

        private static void Scenario_18_RestoreFailureKeepsState(string root)
        {
            Console.WriteLine("== 18. restore failure: row removed externally → refusal, state and bytes unchanged ==");
            Lab l = NewLab(root, "s18", false, true, Plain(3));
            ClassifySession s = l.Session;

            ClassifyResult r = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(r.Ok && s.ClassifiedCount == 1, "decide row 0 (count 1)");

            // Externally remove row 0's line from the file (the operator deleted it in Excel).
            List<string> lines = new List<string>(File.ReadAllLines(l.Sheet));
            List<string> keep = new List<string>();
            for (int i = 0; i < lines.Count; i++)
            {
                string[] cells = CsvUtil.ParseLine(lines[i]);
                if (i > 0 && cells.Length > 0 && cells[0] == Nid(1)) { continue; }
                keep.Add(lines[i]);
            }
            File.WriteAllLines(l.Sheet, keep, new UTF8Encoding(true));
            Check(Reimport(l.Sheet).Count == 2, "row 0 gone from the file");

            byte[] before = BytesOf(l.Sheet);
            int countBefore = s.ClassifiedCount;
            int posBefore = s.Position;
            ClassifyResult gb = s.GoBack();
            Check(!gb.Ok && !gb.Undone, "GoBack Ok=false Undone=false");
            Check(gb.Note.StartsWith("تعذر التراجع", StringComparison.Ordinal), "Note starts with «تعذر التراجع»");
            Check(gb.Note == "تعذر التراجع — الصف لم يعد موجودًا في الشيت.", "exact unmatched Note");
            Check(s.SessionDecisionAt(0) == "NEW", "the decision is kept");
            Check(s.ClassifiedCount == countBefore, "count unchanged");
            Check(s.Position == posBefore && s.Index == 1, "Position/Index unchanged (no move)");
            Check(SameBytes(before, BytesOf(l.Sheet)), "file bytes unchanged (failed restore never persists)");
            CheckLogLine(l, "WARN", "classify-undo " + Nid(1) + " failed — الصف لم يعد موجودًا في الشيت",
                "WARN log exact");

            // Missing sheet file: RestoreClientResult's file guard returns the default
            // result (Updated=0, Unmatched=0, no exception) — the refusal must still
            // carry a reason instead of a dangling «تعذر التراجع — ».
            Lab m = NewLab(root, "s18b", false, true, Plain(2));
            ClassifyResult decided = m.Session.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(decided.Ok && m.Session.ClassifiedCount == 1, "decide row 0 in the missing-file lab");
            File.Delete(m.Sheet);
            int mCount = m.Session.ClassifiedCount;
            int mPos = m.Session.Position;
            ClassifyResult gm = m.Session.GoBack();
            Check(!gm.Ok && !gm.Undone, "missing file → GoBack Ok=false Undone=false");
            Check(gm.Note == "تعذر التراجع — ملف الشيت غير موجود", "Note carries the file reason, not a dangling dash");
            Check(m.Session.SessionDecisionAt(0) == "NEW" && m.Session.ClassifiedCount == mCount,
                "the decision and count are kept");
            Check(m.Session.Position == mPos && m.Session.Index == 1, "no move");
            CheckLogLine(m, "WARN", "classify-undo " + Nid(1) + " failed — ملف الشيت غير موجود", "WARN log exact");
        }

        // ------------------------------------------------- 19. guards

        private static void Scenario_19_Guards(string root)
        {
            Console.WriteLine("== 19. guards: empty-NID row refuses to classify, zero side effects ==");
            RowSpec blank = new RowSpec();
            blank.N = 0; // empty NationalId cell
            Lab l = NewLab(root, "s19", false, true, blank, Plain(2)[1], Plain(3)[2]);
            ClassifySession s = l.Session;
            Check(s.Index == 0, "row 0 shown");
            int logsBefore = l.Logs.Count;
            byte[] before = BytesOf(l.Sheet);

            ClassifyResult r = s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(!r.Ok, "Ok=false");
            Check(r.Note == "هذا الصف بلا رقم قومي — لا يمكن تصنيفه", "exact guard Note");
            Check(s.ClassifiedCount == 0, "nothing counted");
            Check(s.Index == 0 && s.Position == 0, "no move");
            Check(SameBytes(before, BytesOf(l.Sheet)), "sheet untouched");
            Check(l.Logs.Count == logsBefore, "no classify log line");
            Check(LogsOf(l, "OK").Count == 0, "zero OK lines");

            ClassifyResult mp = s.MarkPulled("", false);
            Check(!mp.Ok && mp.Note == "هذا الصف بلا رقم قومي — لا يمكن تصنيفه", "مسحوب refused on the same guard");

            ClassifyResult mv = s.MoveNext();
            Check(mv.Ok && !mv.End && mv.Index == 1, "session still navigable past the blank row");
        }

        // ------------------------------------------------- 20. log formats

        private static void Scenario_20_LogFormats(string root)
        {
            Console.WriteLine("== 20. log formats: classify / classify-undo lines exactly as specified ==");
            Lab l = NewLab(root, "s20", false, true, Plain(3));
            ClassifySession s = l.Session;
            string code = "987654321098";

            s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            s.MarkPulled(code, true);
            s.ApplyDecision(OperatorDecision.RejectedAr, OperatorDecision.RejectedEn, "REJECTED", "", false, "بطاقة منتهية");
            s.GoBack(); // tip-undo row 2
            s.GoBack(); // undo row 1 (PULLED)
            s.GoBack(); // undo row 0 (NEW)
            s.GoBack(); // refusal

            string[] want = new string[]
            {
                "classify " + Nid(1) + " → " + OperatorDecision.NewAr,
                "classify " + Nid(2) + " → " + ClassifySession.PulledAr + " CODE12=" + code,
                "classify " + Nid(3) + " → " + OperatorDecision.RejectedAr + " reject=بطاقة منتهية",
                "classify-undo " + Nid(3) + " ← (بلا قرار) (undone REJECTED)",
                "classify-undo " + Nid(2) + " ← (بلا قرار) (undone PULLED)",
                "classify-undo " + Nid(1) + " ← (بلا قرار) (undone NEW)"
            };
            List<string> ok = LogsOf(l, "OK");
            Check(ok.Count == want.Length, "exactly " + want.Length + " OK lines (got " + ok.Count + ")");
            for (int i = 0; i < want.Length && i < ok.Count; i++)
            {
                Check(ok[i] == want[i], "log[" + i + "] == «" + want[i] + "»" + (ok[i] == want[i] ? "" : " — got «" + ok[i] + "»"));
            }
            if (ok.Count >= 3)
            {
                Check(ok[0].IndexOf("CODE12=", StringComparison.Ordinal) < 0 &&
                      ok[0].IndexOf("reject=", StringComparison.Ordinal) < 0, "plain NEW line: no bracket segments");
                Check(ok[1].IndexOf("CODE12=" + code, StringComparison.Ordinal) >= 0 &&
                      ok[1].IndexOf("reject=", StringComparison.Ordinal) < 0, "مسحوب line: CODE12 only");
                Check(ok[2].IndexOf("reject=بطاقة منتهية", StringComparison.Ordinal) >= 0 &&
                      ok[2].IndexOf("CODE12=", StringComparison.Ordinal) < 0, "رفض line: reject only");
            }
            List<string> warns = LogsOf(l, "WARN");
            bool refused = false;
            for (int i = 0; i < warns.Count; i++)
            {
                if (warns[i].IndexOf("لا يوجد ما يمكن التراجع عنه", StringComparison.Ordinal) >= 0) { refused = true; }
            }
            Check(refused, "refusal logged (WARN)");
        }

        // ------------------------------------------------- 21. vocabulary + tracking immutability

        private static void Scenario_21_VocabularyAndTracking(string root)
        {
            Console.WriteLine("== 21. vocabulary: NEW/PULL/REJECTED/PULLED labels; tracking.csv byte-identical throughout ==");
            Lab l = NewLab(root, "s21", false, true, Plain(3));
            ClassifySession s = l.Session;
            SeedTracking(l);
            byte[] tracking0 = BytesOf(l.Tracking);

            s.ApplyDecision(OperatorDecision.NewAr, OperatorDecision.NewEn, "NEW", "", false, "");
            Check(s.SessionDecisionAt(0) == "NEW" && s.SessionDecisionAt(1) == "" && s.SessionDecisionAt(2) == "",
                "labels NEW / \"\" / \"\"");
            Check(SameBytes(tracking0, BytesOf(l.Tracking)), "tracking.csv byte-identical after decide");

            s.MarkPulled("777", true);
            Check(s.SessionDecisionAt(1) == "PULLED", "label PULLED");
            Check(SameBytes(tracking0, BytesOf(l.Tracking)), "tracking.csv byte-identical after مسحوب");

            s.ApplyDecision(OperatorDecision.RejectedAr, OperatorDecision.RejectedEn, "REJECTED", "", false, "موقوف");
            Check(s.SessionDecisionAt(2) == "REJECTED", "label REJECTED");
            Check(SameBytes(tracking0, BytesOf(l.Tracking)), "tracking.csv byte-identical after رفض");
            Check(s.SessionDecisionAt(-1) == "" && s.SessionDecisionAt(99) == "",
                "out-of-range SessionDecisionAt returns \"\"");

            List<OrderedDictionary> rows = Reimport(l.Sheet);
            Check(!OperatorDecision.NeedsClassify(OperatorDecision.ReadStatus(rows[1])),
                "after مسحوب the row no longer NeedsClassify");
            Check(s.CountPending() == 0, "CountPending 0 with all decisions applied");

            s.GoBack(); // tip-undo row 2
            Check(SameBytes(tracking0, BytesOf(l.Tracking)), "tracking.csv byte-identical after undo #1");
            s.GoBack(); // undo row 1 (PULLED)
            Check(SameBytes(tracking0, BytesOf(l.Tracking)), "tracking.csv byte-identical after undo #2");

            rows = Reimport(l.Sheet);
            Check(OperatorDecision.NeedsClassify(OperatorDecision.ReadStatus(rows[1])),
                "after the undo the pulled row is pending again");
            Check(s.SessionDecisionAt(1) == "", "PULLED label cleared");
            Check(SameBytes(tracking0, BytesOf(l.Tracking)), "tracking.csv byte-identical at the end");
        }

        // ------------------------------------------------- 22. partial write

        private static void Scenario_22_PartialWriteStatusFail(string root)
        {
            Console.WriteLine("== 22. partial write: codes landed, status write failed — decision recorded once, original snapshot kept for the retry's undo ==");
            Lab l = NewLab(root, "s22", false, true, Plain(1));
            ClassifySession s = l.Session;
            string code = "445566";

            // Force the status write to report Updated=0 (the Excel-locked shape)
            // while the codes write goes through for real.
            ClassifySession.WriteStatusOverride = delegate(string p, string n, string sar, string sen, string nt)
            {
                return new SheetUpdateResult();
            };
            ClassifyResult r;
            try
            {
                r = s.MarkPulled(code, true);
            }
            finally
            {
                ClassifySession.WriteStatusOverride = null;
            }

            Check(!r.Ok && !r.Decided, "Ok=false, Decided=false");
            Check(r.Note == "الكود حُفظ لكن الحالة لم تُحفظ على الشيت — أغلق ملف الشيت من Excel إن كان مفتوحًا ثم أعد المحاولة.",
                "exact partial-write Note");
            Check(s.ClassifiedCount == 1, "ClassifiedCount == 1 (recorded so رجوع can revert the stray codes)");
            Check(s.SessionDecisionAt(0) == "PULLED", "SessionDecisionAt(0) == PULLED");
            Check(s.Index == 0 && s.Position == 0 && s.Trail.Count == 1, "no move");
            Check(s.CanUndoCurrent && !s.CanGoBack,
                "the failed row is the in-place undo candidate (رجوع reverts the stray codes)");
            CheckLogLine(l, "WARN", "classify " + Nid(1) + " → " + ClassifySession.PulledAr + " — الحالة لم تُحفظ",
                "partial-write WARN line");

            // The codes write landed on the sheet; the status did not.
            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], code, "CODE12 landed despite the failure");
            CheckPair(rows, 0, SheetSync.ResultArabic[1], SheetSync.ResultEnglish[1], code, "NIN landed despite the failure");
            CheckPair(rows, 0, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], "", "الحالة NOT written");
            CheckPair(rows, 0, SheetSync.ResultArabic[4], SheetSync.ResultEnglish[4], "", "ملاحظات NOT written");
            // The in-memory row mirrors the codes but not the status.
            Check(CsvUtil.Get(l.Rows[0], "كود 12", "CODE12") == code, "in-memory row mirrors CODE12");
            Check(CsvUtil.Get(l.Rows[0], "الحالة", "Status") == "", "in-memory row does NOT mirror الحالة");

            // Retry with the seam cleared: the write lands, the count stays at 1 and
            // the ORIGINAL (pre-session, codes-empty) snapshot is kept.
            ClassifyResult r2 = s.MarkPulled(code, true);
            Check(r2.Ok && r2.Decided && r2.End, "retry succeeds (Ok/Decided/End)");
            Check(s.ClassifiedCount == 1, "no double count on the retry");
            Check(s.SessionDecisionAt(0) == "PULLED", "label still PULLED after the retry");
            CheckLogLine(l, "OK", "classify " + Nid(1) + " → " + ClassifySession.PulledAr + " CODE12=" + code,
                "retry OK log line");

            // The undo restores the ORIGINAL snapshot — codes empty again.
            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone && gb.Decision == "PULLED", "GoBack undoes the retried decision");
            Check(s.ClassifiedCount == 0, "count back to 0");
            rows = Reimport(l.Sheet);
            CheckPair(rows, 0, SheetSync.ResultArabic[2], SheetSync.ResultEnglish[2], "", "CODE12 restored to the pre-session empty");
            CheckPair(rows, 0, SheetSync.ResultArabic[1], SheetSync.ResultEnglish[1], "", "NIN restored to the pre-session empty");
            CheckPair(rows, 0, SheetSync.ResultArabic[0], SheetSync.ResultEnglish[0], "", "الحالة restored to empty");
            ClassifyResult gb2 = s.GoBack();
            Check(!gb2.Ok && gb2.Note == "لا يوجد ما يمكن التراجع عنه", "one more GoBack refuses");
        }

        // ------------------------------------------------- 23. split pair snapshot

        private static void Scenario_23_SplitPairSnapshot(string root)
        {
            Console.WriteLine("== 23. split pair: الحالة=\"\" + Status=NEW (ReadStatus's guard case) survives a decision + undo ==");
            RowSpec exported = new RowSpec();
            exported.N = 1;
            exported.StatusAr = "";
            exported.StatusEn = "NEW";
            Lab l = NewLab(root, "s23", false, true, exported);
            ClassifySession s = l.Session;
            List<OrderedDictionary> before = Reimport(l.Sheet);
            Check(OperatorDecision.ReadStatus(before[0]) == "NEW" &&
                  !OperatorDecision.NeedsClassify(OperatorDecision.ReadStatus(before[0])),
                "fixture: the row reads NEW before the session");

            ClassifyResult r = s.ApplyDecision(OperatorDecision.RejectedAr, OperatorDecision.RejectedEn,
                "REJECTED", "", false, "موقوف");
            Check(r.Ok && r.End, "decide (single row → end state)");
            List<OrderedDictionary> rows = Reimport(l.Sheet);
            CheckPair(rows, 0, "الحالة", "الحالة", OperatorDecision.RejectedAr, "الحالة written");
            CheckPair(rows, 0, "Status", "Status", OperatorDecision.RejectedEn, "Status written");

            ClassifyResult gb = s.GoBack();
            Check(gb.Ok && gb.Undone && gb.Decision == "REJECTED", "in-place undo at the end state");
            rows = Reimport(l.Sheet);
            CheckPair(rows, 0, "الحالة", "الحالة", "", "الحالة back to EMPTY (its own pre-session value)");
            CheckPair(rows, 0, "Status", "Status", "NEW",
                "Status back to NEW (its own value — not collapsed into the Arabic column)");
            Check(OperatorDecision.ReadStatus(rows[0]) == "NEW" &&
                  !OperatorDecision.NeedsClassify(OperatorDecision.ReadStatus(rows[0])),
                "the row reads NEW again after the undo");
            CheckFileLine(l, 0, "row restored to the exact fixture line");
            Check(s.ClassifiedCount == 0, "count 0");
        }

        // a fresh log sink for labs rebuilt mid-scenario
        private static Action<string, string> LogSink(Lab l)
        {
            return delegate(string m, string lvl)
            {
                l.Logs.Add(lvl + "|" + m);
                Console.WriteLine("      [" + lvl + "] " + m);
            };
        }
    }
}
