// =============================================================================
//  SheetPurgeCheck.cs - standalone check driver for SheetPurge + the push result +
//  the pulled-row filter of the remote docs inventory.
//
//  No test framework in this repo: compile the robot core plus this file into a
//  console exe and run it. Every scenario prints PASS/FAIL; exit code 1 on any FAIL.
//
//    csc /nologo /out:SheetPurgeCheck.exe Core\*.cs Tools\SheetPurgeCheck.cs ^
//        /r:System.dll /r:System.Core.dll /r:System.Security.dll /r:System.Drawing.dll ^
//        /r:System.Windows.Forms.dll /r:System.IO.Compression.dll ^
//        /r:System.IO.Compression.FileSystem.dll /r:System.Web.Extensions.dll
//    SheetPurgeCheck.exe   -> prints PASS/FAIL per scenario, exit code 1 on any FAIL
//
//  Runs in offline mode against a temp folder that plays the SFTP inbox — no sftp.exe,
//  never the real inbox, cache, config, docs or state. The remote {NID} deletion
//  (SftpInbox.DeleteRemoteDocTrees) needs a live SFTP link and is NOT covered here.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Reflection;
using System.Text;
using RbaCore;

namespace RpaTools
{
    internal static class SheetPurgeCheck
    {
        private static int _failures;
        private static int _checks;
        private static Action<string, string> _log;

        private sealed class Lab
        {
            public string Dir;
            public string Inbox;
            public string InboxSheet;
            public string Base;
            public string Docs;
            public string Working;
            public BotConfig Cfg;
        }

        private static int Main(string[] argv)
        {
            bool quiet = argv.Length > 0 && argv[0] == "--quiet";
            _log = delegate(string m, string l)
            {
                if (quiet && l == "INFO") { return; }
                Console.WriteLine("    [" + l + "] " + m);
            };
            string root = Path.Combine(Path.GetTempPath(), "rpa-purge-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Lab a = Scenario_FetchFirstDeliveredOnly(root);
                Scenario_SecondPurgeTakestheRest(a);
                Scenario_Rollback(root);
                Scenario_MinAge(root);
                Scenario_Guards(root);
                Scenario_DuplicateRowId(root);
                Scenario_InventoryFilter(root);
                Scenario_NoDocsRoot(root);
                Scenario_MinAgeFloor(root);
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
            // 14 digits, century 2 (1900s female) — parsed by EgyptId without throwing.
            return "2900101" + n.ToString("00000") + "7";
        }

        private static void WriteAll(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text, new UTF8Encoding(true));
        }

        // An offline lab: <dir>\inbox\customer_kyc.csv plays the server, synced once and
        // normalised like OperatorFlow.PrepareSheet does, then pushed so the inbox holds
        // the working shape. Docs land under <dir>\docs\{NID}.
        private static Lab NewLab(string root, string name, int rows, int minAgeDays)
        {
            Lab l = new Lab();
            l.Dir = Path.Combine(root, name);
            l.Inbox = Path.Combine(l.Dir, "inbox");
            l.InboxSheet = Path.Combine(l.Inbox, "customer_kyc.csv");
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("RowId,Client Name,ID Number,Mobile,Address");
            for (int i = 1; i <= rows; i++)
            {
                sb.AppendLine(i + ",Client " + i + "," + Nid(i) + ",0100000000" + (i % 10) + ",Street " + i + " Cairo");
            }
            WriteAll(l.InboxSheet, sb.ToString());
            l.Base = Path.Combine(l.Dir, "base");
            Directory.CreateDirectory(l.Base);
            // Same layout as the lab mirror: the docs root is inbox\docs\{NID}.
            l.Docs = Path.Combine(l.Inbox, "docs");
            Directory.CreateDirectory(l.Docs);

            l.Cfg = new BotConfig();
            l.Cfg.BaseDir = l.Base;
            l.Cfg.StateDir = Path.Combine(l.Base, "state");
            l.Cfg.ConfigDir = Path.Combine(l.Base, "config");
            l.Cfg.SftpOfflineMode = true;
            l.Cfg.SftpLocalRoot = l.Dir;
            l.Cfg.Settings.PurgeMinAgeDays = minAgeDays;

            // No ScansRoot during the sync: the pull resolves inbox\docs itself.
            SftpInbox.LastWorkingSheet = "";
            SftpSyncResult sync = SftpInbox.Sync(l.Cfg, _log);
            Check(sync.Ok, name + ": offline sync ok (" + sync.Mode + ")");
            if (!sync.Ok) { throw new Exception("sync failed: " + sync.Note); }
            l.Cfg.ScansRoot = l.Docs;
            l.Working = KycSheetAdapter.NormalizeToWorkingSheet(sync.SheetPath, l.Docs, "1095", _log);
            l.Cfg.SheetPath = l.Working;
            SftpInbox.LastDocsRoot = l.Docs;
            SftpInbox.PushSheetToInbox(l.Cfg, l.Working, _log);
            Check(CsvUtil.ReadCsv(l.InboxSheet).Count == rows, name + ": inbox holds " + rows + " working-shape rows");
            return l;
        }

        // «سحب أكواد» / CODES_PULLED with its CODE12 on the working sheet; optionally pushed.
        private static void MarkPulled(Lab l, int n, string code12, bool push)
        {
            SheetSync.WriteClientStatus(l.Working, Nid(n), "سحب أكواد", "CODES_PULLED", "pull ok", true);
            SheetSync.WriteClientCodes(l.Working, Nid(n), code12, code12);
            if (push) { SftpInbox.PushSheetToInbox(l.Cfg, l.Working, _log); }
        }

        private static void MakeDocs(string docsRoot, string nid, string ext)
        {
            string dir = Path.Combine(docsRoot, nid);
            Directory.CreateDirectory(dir);
            byte[] img = new byte[512];
            for (int i = 0; i < img.Length; i++) { img[i] = (byte)(i * 7); }
            File.WriteAllBytes(Path.Combine(dir, "01." + ext), img);
            File.WriteAllBytes(Path.Combine(dir, "02." + ext), img);
        }

        private static string Code(int n)
        {
            return (100000000000L + n).ToString();
        }

        private static List<string> Nids(string sheetPath)
        {
            List<string> nids = new List<string>();
            List<OrderedDictionary> rows = CsvUtil.ReadCsv(sheetPath);
            for (int i = 0; i < rows.Count; i++)
            {
                nids.Add(KycSheetAdapter.ExportNationalId(rows[i]));
            }
            return nids;
        }

        private static bool SameSet(List<string> a, List<string> b)
        {
            if (a.Count != b.Count) { return false; }
            List<string> x = new List<string>(a);
            List<string> y = new List<string>(b);
            x.Sort(StringComparer.Ordinal);
            y.Sort(StringComparer.Ordinal);
            for (int i = 0; i < x.Count; i++)
            {
                if (x[i] != y[i]) { return false; }
            }
            return true;
        }

        // The export appends rows to the server (the inbox sheet) while nobody watches.
        private static void AppendServerRows(Lab l, int fromRow, int toRow)
        {
            string[] header = SheetSync.ReadHeader(l.InboxSheet);
            List<OrderedDictionary> rows = CsvUtil.ReadCsv(l.InboxSheet);
            for (int i = fromRow; i <= toRow; i++)
            {
                OrderedDictionary raw = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
                raw["RowId"] = i.ToString();
                raw["Client Name"] = "Client " + i;
                raw["ID Number"] = Nid(i);
                raw["Mobile"] = "0100000000" + (i % 10);
                raw["Address"] = "Street " + i + " Cairo";
                rows.Add(KycSheetAdapter.NormalizeRow(raw, i, l.Docs, "1095"));
            }
            CsvUtil.WriteCsv(l.InboxSheet, header, rows);
        }

        // ------------------------------------------ 1. fetch first, delivered only

        private static Lab Scenario_FetchFirstDeliveredOnly(string root)
        {
            Console.WriteLine("== fetch first; only DELIVERED CODES_PULLED rows go; folders follow ==");
            Lab l = NewLab(root, "main", 6, 1);
            MakeDocs(l.Docs, Nid(1), "jpg");
            MakeDocs(l.Docs, Nid(2), "jpg");
            MakeDocs(l.Docs, Nid(3), "jpg");
            MakeDocs(l.Docs, Nid(4), "jpg");
            MakeDocs(l.Docs, Nid(6), "jpg");
            MakeDocs(l.Docs, Nid(90), "jpg");                  // orphan: no row claims it
            MakeDocs(l.Docs, Nid(91), "txt");                  // not a client folder (no image)
            MakeDocs(l.Docs, "misc", "jpg");                   // not a NID name

            MarkPulled(l, 1, Code(1), true);
            MarkPulled(l, 4, Code(4), true);
            SheetSync.WriteClientStatus(l.Working, Nid(3), "جديد", "NEW", "classified", true);
            SheetSync.WriteClientStatus(l.Working, Nid(5), "موقوف", "SUSPENDED", "held", true);
            SftpInbox.PushSheetToInbox(l.Cfg, l.Working, _log);
            MarkPulled(l, 6, Code(6), true);
            SheetSync.WriteClientCodes(l.Working, Nid(6), Code(99), Code(99));   // server has another code
            MarkPulled(l, 2, Code(2), false);                  // pulled here, never pushed (last: no push after)
            AppendServerRows(l, 7, 8);                         // the export adds two clients

            // The floor is 1 day, so a just-now stamp is too recent: backdate the pull
            // stamps on the working sheet only — no push, so row 2 (pulled, never
            // pushed) stays undelivered. Delivery never looks at stamps anyway.
            SetStamp(l, Nid(1), DateTime.Now.AddDays(-2), false);
            SetStamp(l, Nid(2), DateTime.Now.AddDays(-2), false);
            SetStamp(l, Nid(4), DateTime.Now.AddDays(-2), false);
            SetStamp(l, Nid(6), DateTime.Now.AddDays(-2), false);

            PurgePlan p = SheetPurge.Plan(l.Cfg, _log);
            Check(p.Ok, "plan ok (" + p.Note + ")");
            Check(p.ServerRowsAppended == 2, "server's 2 new rows were merged in BEFORE anything is removed (got " + p.ServerRowsAppended + ")");
            Check(p.RowsBefore == 8, "rows before = 8 (got " + p.RowsBefore + ")");
            Check(p.RemovableRows == 2, "removable = 2 (rows 1 and 4: delivered CODES_PULLED) (got " + p.RemovableRows + ")");
            Check(p.UndeliveredRows == 2, "undelivered kept = 2 (row 2 not pushed, row 6 code differs) (got " + p.UndeliveredRows + ")");
            Check(p.TooRecentRows == 0 && p.UnknownAgeRows == 0, "no row kept for age/timestamp");
            Check(p.KeptRows == 6, "kept = 6 (got " + p.KeptRows + ")");
            Check(p.LocalFolders.Count == 2, "2 local {NID} folders to delete (got " + p.LocalFolders.Count + ")");
            Check(p.OrphanFolders.Count == 1, "1 orphan folder (NID 90 only) (got " + p.OrphanFolders.Count + ")");
            Check(!p.RemoteMode && p.RemoteNids == 0, "offline: no remote folder pass");
            Check(SheetPurge.DescribePlan(p).IndexOf("سيُحذف: 2") >= 0, "confirm text carries the counts");
            string keptTemp = Path.GetDirectoryName(p.ServerCopyPath);
            Check(!string.IsNullOrEmpty(p.ServerCopyPath) && Directory.Exists(keptTemp), "plan keeps the fetched server copy for the comparison");

            PurgeResult r = SheetPurge.Execute(p, l.Cfg, _log, null);
            Check(r.Ok && r.Delivered, "execute ok + delivered (" + r.Note + ")");
            Check(!r.RolledBack, "not rolled back");
            Check(r.RowsBefore == 8 && r.RowsAfter == 6 && r.RemovedRows == 2, "sheet 8 → 6, removed 2");
            List<string> expect = new List<string> { Nid(2), Nid(3), Nid(5), Nid(6), Nid(7), Nid(8) };
            Check(SameSet(Nids(l.Working), expect), "working sheet keeps 2,3,5,6,7,8");
            Check(SameSet(Nids(l.InboxSheet), expect), "server (inbox) sheet keeps 2,3,5,6,7,8 — rows 1 and 4 gone there too");
            Check(string.Equals(SheetSync.ReadHeader(l.Working)[0], KycSheetAdapter.RowIdColumn, StringComparison.OrdinalIgnoreCase),
                "RowId still the first column");
            Check(File.Exists(r.BackupPath) && CsvUtil.ReadCsv(r.BackupPath).Count == 8, "backup holds the pre-purge 8 rows");
            List<OrderedDictionary> audit = CsvUtil.ReadCsv(r.AuditPath);
            Check(audit.Count == 2 && CsvUtil.Get(audit[0], "NationalId", "") == Nid(1) &&
                  CsvUtil.Get(audit[0], "CODE12", "") == Code(1) && CsvUtil.Get(audit[1], "NationalId", "") == Nid(4),
                "audit lists exactly rows 1 and 4 with their codes");
            Check(CsvUtil.Get(audit[0], "LocalDocs", "") == SheetPurge.DocsOk &&
                  CsvUtil.Get(audit[0], "RemoteDocs", "") == SheetPurge.DocsNone,
                "audit: local folders ok, remote none (offline)");
            Check(!Directory.Exists(Path.Combine(l.Docs, Nid(1))) && !Directory.Exists(Path.Combine(l.Docs, Nid(4))),
                "local {NID} folders of rows 1 and 4 deleted");
            Check(Directory.Exists(Path.Combine(l.Docs, Nid(2))) && Directory.Exists(Path.Combine(l.Docs, Nid(3))) &&
                  Directory.Exists(Path.Combine(l.Docs, Nid(6))),
                "folders of kept rows 2, 3, 6 untouched");
            Check(!Directory.Exists(Path.Combine(l.Docs, Nid(90))), "orphan folder NID 90 deleted");
            Check(Directory.Exists(Path.Combine(l.Docs, Nid(91))), "NID folder without images (txt only) left alone");
            Check(Directory.Exists(Path.Combine(l.Docs, "misc")), "non-NID folder left alone");
            Check(r.LocalFoldersDeleted == 2 && r.OrphanFoldersDeleted == 1 && r.LocalFolderFailures == 0, "counts: 2 + 1 deleted, 0 failed");
            Check(p.ServerCopyPath == "" && !Directory.Exists(keptTemp), "plan released its server copy (temp folder gone)");
            SheetMergeResult back = SheetMerge.Merge(l.Working, l.InboxSheet, l.Docs, "1095", _log);
            Check(back.Ok && back.Appended == 0, "a merge from the server afterwards appends nothing (rows do not come back)");
            Check(SheetPurge.DescribeResult(r).IndexOf("تم") >= 0, "result text says done");
            return l;
        }

        // --------------------------------- 2. the push delivered the kept rows → next

        private static void Scenario_SecondPurgeTakestheRest(Lab l)
        {
            Console.WriteLine("== rows kept as undelivered rode the purge's own push: the next purge takes them ==");
            PurgePlan p = SheetPurge.Plan(l.Cfg, _log);
            Check(p.Ok && p.RemovableRows == 2 && p.UndeliveredRows == 0,
                "rows 2 and 6 are delivered now → removable (got " + p.RemovableRows + "/" + p.UndeliveredRows + ")");
            PurgeResult r = SheetPurge.Execute(p, l.Cfg, _log, null);
            List<string> expect = new List<string> { Nid(3), Nid(5), Nid(7), Nid(8) };
            Check(r.Ok && SameSet(Nids(l.Working), expect), "sheet keeps 3,5,7,8");
            Check(!Directory.Exists(Path.Combine(l.Docs, Nid(2))) && !Directory.Exists(Path.Combine(l.Docs, Nid(6))),
                "folders of rows 2 and 6 deleted this time");
            Check(CsvUtil.ReadCsv(r.AuditPath).Count == 4, "audit now lists 4 rows");
            PurgePlan done = SheetPurge.Plan(l.Cfg, _log);
            Check(done.Ok && done.RemovableRows == 0 && done.OrphanFolders.Count == 0, "nothing left to purge");
            done.Release();
        }

        // ------------------------------------------------------- 3. push not delivered

        private static void Scenario_Rollback(string root)
        {
            Console.WriteLine("== push cannot write the server copy → sheet restored, nothing deleted ==");
            Lab l = NewLab(root, "rollback", 4, 1);
            MakeDocs(l.Docs, Nid(1), "jpg");
            MakeDocs(l.Docs, Nid(2), "jpg");
            MarkPulled(l, 1, Code(1), true);
            MarkPulled(l, 2, Code(2), true);
            SetStamp(l, Nid(1), DateTime.Now.AddDays(-2), false);
            SetStamp(l, Nid(2), DateTime.Now.AddDays(-2), false);
            PurgePlan p = SheetPurge.Plan(l.Cfg, _log);
            Check(p.Ok && p.RemovableRows == 2, "plan: 2 removable");

            // Excel has the inbox sheet open: nothing can be written to it.
            FileStream held = new FileStream(l.InboxSheet, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            PurgeResult r;
            try
            {
                r = SheetPurge.Execute(p, l.Cfg, _log, null);
            }
            finally
            {
                held.Dispose();
            }
            Check(!r.Ok && !r.Delivered && r.RolledBack, "execute reports: not delivered, rolled back (" + r.Note + ")");
            Check(SameSet(Nids(l.Working), new List<string> { Nid(1), Nid(2), Nid(3), Nid(4) }), "working sheet back to 4 rows");
            List<OrderedDictionary> rows = CsvUtil.ReadCsv(l.Working);
            Check(SheetSync.IsAlreadyProcessed(rows[0]) && SheetSync.IsAlreadyProcessed(rows[1]), "rows 1 and 2 are still CODES_PULLED");
            Check(Directory.Exists(Path.Combine(l.Docs, Nid(1))) && Directory.Exists(Path.Combine(l.Docs, Nid(2))), "local folders untouched");
            Check(!File.Exists(r.AuditPath) || CsvUtil.ReadCsv(r.AuditPath).Count == 0, "audit carries no row of the rolled-back run");
            Check(File.Exists(r.BackupPath), "backup kept");
            Check(SheetPurge.DescribeResult(r).IndexOf("لم يتم الحذف") >= 0, "result text says it was not done");

            // The push result itself.
            FileStream held2 = new FileStream(l.InboxSheet, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            SheetPushResult blocked;
            try
            {
                blocked = SftpInbox.PushSheetToInbox(l.Cfg, l.Working, _log);
            }
            finally
            {
                held2.Dispose();
            }
            Check(blocked != null && !blocked.Delivered && !blocked.Remote, "push result: not delivered while the inbox sheet is locked");
            SheetPushResult ok = SftpInbox.PushSheetToInbox(l.Cfg, l.Working, _log);
            Check(ok != null && ok.Delivered && !ok.Remote, "push result: delivered once the sheet is free again");

            // And now the purge simply succeeds.
            PurgePlan again = SheetPurge.Plan(l.Cfg, _log);
            PurgeResult r2 = SheetPurge.Execute(again, l.Cfg, _log, null);
            Check(r2.Ok && r2.RemovedRows == 2 && SameSet(Nids(l.Working), new List<string> { Nid(3), Nid(4) }),
                "retry after the fix removes rows 1 and 2");
        }

        // ---------------------------------------------------------------- 4. minimum age

        private static void Scenario_MinAge(string root)
        {
            Console.WriteLine("== a row pulled days ago goes; one pulled just now stays ==");
            Lab l = NewLab(root, "age", 3, 7);
            MarkPulled(l, 1, Code(1), true);
            MarkPulled(l, 2, Code(2), true);
            SetStamp(l, Nid(1), DateTime.Now.AddDays(-10), true);
            SetStamp(l, Nid(2), DateTime.Now.AddHours(-3), true);
            PurgePlan p = SheetPurge.Plan(l.Cfg, _log);
            Check(p.Ok && p.MinAgeDays == 7, "plan carries the configured minimum age");
            Check(p.RemovableRows == 1 && p.TooRecentRows == 1, "1 removable (10 days old), 1 too recent (3 hours) (got " +
                p.RemovableRows + "/" + p.TooRecentRows + ")");
            PurgeResult r = SheetPurge.Execute(p, l.Cfg, _log, null);
            Check(r.Ok && SameSet(Nids(l.Working), new List<string> { Nid(2), Nid(3) }), "only the old row left the sheet");
        }

        // Rewrite the pull stamp. push=true also pushes the working sheet (as the age
        // scenario does, to keep the server copy in step); push=false backdates the
        // working sheet only — enough for Plan, which reads the age from the working
        // sheet, and safe because delivery never looks at stamps.
        private static void SetStamp(Lab l, string nid, DateTime when, bool push)
        {
            string[] header = SheetSync.ReadHeader(l.Working);
            List<OrderedDictionary> rows = CsvUtil.ReadCsv(l.Working);
            string stamp = when.ToString("yyyy-MM-dd HH:mm:ss");
            for (int i = 0; i < rows.Count; i++)
            {
                if (KycSheetAdapter.ExportNationalId(rows[i]) != nid) { continue; }
                rows[i]["LastUpdated"] = stamp;
                rows[i]["آخر تحديث"] = stamp;
            }
            CsvUtil.WriteCsv(l.Working, header, rows);
            if (push) { SftpInbox.PushSheetToInbox(l.Cfg, l.Working, _log); }
        }

        // -------------------------------------------------------------------- 5. guards

        private static void Scenario_Guards(string root)
        {
            Console.WriteLine("== guards: NID names, docs root, stamps ==");
            Check(SheetPurge.IsNid("12345678901234") && SheetPurge.IsNid("1234567890"), "NID: digits, 10 or more");
            Check(!SheetPurge.IsNid("1234") && !SheetPurge.IsNid("1234567890a") && !SheetPurge.IsNid("") && !SheetPurge.IsNid(null),
                "NID: shorter, with a letter, empty, null are not NIDs");
            Check(SheetPurge.IsNid(" 1234567890 "), "NID: surrounding blanks tolerated");
            string volume = Path.GetPathRoot(Path.GetTempPath());
            Check(!SheetPurge.IsSafeDocsRoot(volume), "a filesystem root (" + volume + ") is never a docs root");
            Check(!SheetPurge.IsSafeDocsRoot(Path.Combine(Path.GetTempPath(), "rpa-no-such-dir-" + Guid.NewGuid().ToString("N"))),
                "a missing folder is not a docs root");
            Check(SheetPurge.ResolveWorkingSheet(null) == "", "null config → no sheet");
            DateTime? stamp = SheetPurge.ReadStamp("2026-12-01 09:30:00");
            Check(stamp.HasValue && stamp.Value.Year == 2026 && stamp.Value.Minute == 30, "pull stamp parsed");
            Check(!SheetPurge.ReadStamp("").HasValue && !SheetPurge.ReadStamp("yesterday").HasValue, "no stamp → unknown age");
        }

        // --------------------------------------------- 6. duplicate RowId, one not pulled

        private static void Scenario_DuplicateRowId(string root)
        {
            Console.WriteLine("== a duplicate RowId on a row that is NOT pulled stays, with its folder ==");
            Lab l = NewLab(root, "dup", 3, 1);
            MakeDocs(l.Docs, Nid(2), "jpg");
            MakeDocs(l.Docs, Nid(5), "jpg");
            string[] header = SheetSync.ReadHeader(l.Working);
            List<OrderedDictionary> rows = CsvUtil.ReadCsv(l.Working);
            OrderedDictionary dup = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < header.Length; i++) { dup[header[i]] = CsvUtil.Get(rows[1], header[i], ""); }
            dup["NationalId"] = Nid(5);
            dup["DocsFolder"] = Nid(5);
            dup["Name"] = "Client five";
            dup["الحالة"] = OperatorDecision.NewAr;
            dup["Status"] = OperatorDecision.NewEn;
            rows.Add(dup);
            CsvUtil.WriteCsv(l.Working, header, rows);
            SftpInbox.PushSheetToInbox(l.Cfg, l.Working, _log);
            MarkPulled(l, 2, Code(2), true);
            SetStamp(l, Nid(2), DateTime.Now.AddDays(-2), false);   // over the 1-day floor
            Check(CsvUtil.Get(CsvUtil.ReadCsv(l.Working)[3], "Status", "") == "NEW", "duplicate RowId 2 with NID 5 is NEW");

            PurgePlan p = SheetPurge.Plan(l.Cfg, _log);
            Check(p.Ok && p.RemovableRows == 1, "only the pulled RowId 2 is removable (got " + p.RemovableRows + ")");
            PurgeResult r = SheetPurge.Execute(p, l.Cfg, _log, null);
            List<OrderedDictionary> after = CsvUtil.ReadCsv(l.Working);
            Check(r.Ok && after.Count == 3 && KycSheetAdapter.ExportNationalId(after[2]) == Nid(5) &&
                  CsvUtil.Get(after[2], "Status", "") == "NEW",
                "the NEW duplicate (RowId 2, NID 5) stays");
            Check(!Directory.Exists(Path.Combine(l.Docs, Nid(2))) && Directory.Exists(Path.Combine(l.Docs, Nid(5))),
                "folder of NID 2 deleted, folder of NID 5 (still claimed) kept");
        }

        // ------------------------------------------- 7. remote inventory skips pulled rows

        private static void Scenario_InventoryFilter(string root)
        {
            Console.WriteLine("== the remote docs inventory no longer lists pulled rows' NIDs ==");
            string dir = Path.Combine(root, "inventory");
            Directory.CreateDirectory(dir);
            string withStatus = Path.Combine(dir, "with_status.csv");
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("RowId,Name,ID Number,Mobile,Status,الحالة");
            sb.AppendLine("1,One," + Nid(1) + ",0100,CODES_PULLED,سحب أكواد");
            sb.AppendLine("2,Two," + Nid(2) + ",0100,PULL,سحب أكواد");
            sb.AppendLine("3,Three," + Nid(3) + ",0100,NEW,جديد");
            sb.AppendLine("4,Four," + Nid(4) + ",0100,,");
            sb.AppendLine("5,Five," + Nid(5) + ",0100,codes_pulled,");
            sb.AppendLine("6,Six," + Nid(6) + ",0100,PULL,سحب");
            WriteAll(withStatus, sb.ToString());
            string plain = Path.Combine(dir, "plain.csv");
            WriteAll(plain, "RowId,Name,ID Number,Mobile\n1,One," + Nid(1) + ",0100\n2,Two," + Nid(2) + ",0100\n");

            List<string> ids;
            int skipped = Inventory(withStatus, out ids);
            Check(skipped == 3, "3 pulled rows skipped (CODES_PULLED / سحب أكواد in either column) (got " + skipped + ")");
            Check(ids.Count == 3 && ids[0] == Nid(3) && ids[1] == Nid(4) && ids[2] == Nid(6),
                "inventoried: the NEW, the unclassified and the سحب-to-do rows");
            skipped = Inventory(plain, out ids);
            Check(skipped == 0 && ids.Count == 2, "a sheet without status columns: every NID inventoried");
        }

        private static int Inventory(string sheetPath, out List<string> ids)
        {
            MethodInfo m = typeof(SftpInbox).GetMethod("ReadSheetNationalIds", BindingFlags.NonPublic | BindingFlags.Static);
            if (m == null) { throw new Exception("SftpInbox.ReadSheetNationalIds not found"); }
            object[] args = new object[] { sheetPath, 100000, null };
            ids = (List<string>)m.Invoke(null, args);
            return (int)args[2];
        }

        // ----------------------------------------------------------- 8. no docs root

        private static void Scenario_NoDocsRoot(string root)
        {
            Console.WriteLine("== no docs root: rows go, folders are not touched ==");
            Lab l = NewLab(root, "nodocs", 3, 1);
            MarkPulled(l, 1, Code(1), true);
            SetStamp(l, Nid(1), DateTime.Now.AddDays(-2), false);   // over the 1-day floor
            l.Cfg.ScansRoot = "";
            SftpInbox.LastDocsRoot = "";
            PurgePlan p = SheetPurge.Plan(l.Cfg, _log);
            Check(p.Ok && p.DocsRoot == "" && p.LocalFolders.Count == 0 && p.OrphanFolders.Count == 0, "plan has no docs root");
            PurgeResult r = SheetPurge.Execute(p, l.Cfg, _log, null);
            Check(r.Ok && r.RemovedRows == 1 && r.LocalFoldersDeleted == 0, "row removed, no folder touched");
            Check(CsvUtil.Get(CsvUtil.ReadCsv(r.AuditPath)[0], "LocalDocs", "") == SheetPurge.DocsNone, "audit says: no local docs root");
        }

        // ------------------------------------ 9. the minimum age never goes below 1 day

        private static void Scenario_MinAgeFloor(string root)
        {
            Console.WriteLine("== purgeMinAgeDays below 1 is a misconfiguration, not a faster purge ==");
            Lab l = NewLab(root, "floor", 2, 0);               // 0 meant "no minimum" once — never now
            MarkPulled(l, 1, Code(1), true);
            PurgePlan p = SheetPurge.Plan(l.Cfg, _log);
            Check(p.Ok && p.MinAgeDays == 1, "plan clamps a 0-day minimum to 1 (got " + p.MinAgeDays + ")");
            Check(p.RemovableRows == 0 && p.TooRecentRows == 1,
                "the just-pulled row is too recent — nothing removable (got " + p.RemovableRows + "/" + p.TooRecentRows + ")");
            p.Release();

            // The loader refuses it too: settings.json with 0 or a negative falls back to
            // the default; 1 itself is accepted.
            WriteAll(Path.Combine(l.Cfg.ConfigDir, "settings.json"), "{ \"purgeMinAgeDays\": 0 }");
            BotConfig loaded = BotConfig.Load(l.Cfg.BaseDir);
            Check(loaded.Settings.PurgeMinAgeDays == BotSettings.DefaultPurgeMinAgeDays,
                "load: purgeMinAgeDays 0 → default " + BotSettings.DefaultPurgeMinAgeDays + " (got " + loaded.Settings.PurgeMinAgeDays + ")");
            WriteAll(Path.Combine(l.Cfg.ConfigDir, "settings.json"), "{ \"purgeMinAgeDays\": -3 }");
            loaded = BotConfig.Load(l.Cfg.BaseDir);
            Check(loaded.Settings.PurgeMinAgeDays == BotSettings.DefaultPurgeMinAgeDays,
                "load: purgeMinAgeDays -3 → default (got " + loaded.Settings.PurgeMinAgeDays + ")");
            WriteAll(Path.Combine(l.Cfg.ConfigDir, "settings.json"), "{ \"purgeMinAgeDays\": 1 }");
            loaded = BotConfig.Load(l.Cfg.BaseDir);
            Check(loaded.Settings.PurgeMinAgeDays == 1,
                "load: purgeMinAgeDays 1 is accepted (got " + loaded.Settings.PurgeMinAgeDays + ")");
        }
    }
}
