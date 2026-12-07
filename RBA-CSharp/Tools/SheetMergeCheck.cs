// =============================================================================
//  SheetMergeCheck.cs - standalone check driver for SheetMerge / SftpInbox refresh.
//
//  No test framework in this repo: compile the robot core plus this file into a
//  console exe and run it. Every scenario prints PASS/FAIL; exit code 1 on any FAIL.
//
//    csc /nologo /out:SheetMergeCheck.exe Core\*.cs Tools\SheetMergeCheck.cs ^
//        /r:System.dll /r:System.Core.dll /r:System.Security.dll /r:System.Drawing.dll ^
//        /r:System.Windows.Forms.dll /r:System.IO.Compression.dll ^
//        /r:System.IO.Compression.FileSystem.dll /r:System.Web.Extensions.dll
//    SheetMergeCheck.exe   -> prints PASS/FAIL per scenario, exit code 1 on any FAIL
//
//  Uses only the temp folder — never the real inbox, cache or config.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Threading;
using RbaCore;

namespace RpaTools
{
    internal static class SheetMergeCheck
    {
        private static int _failures;
        private static int _checks;

        private static int Main(string[] argv)
        {
            string root = Path.Combine(Path.GetTempPath(), "rpa-merge-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Action<string, string> log = delegate(string m, string l)
            {
                Console.WriteLine("    [" + l + "] " + m);
            };
            try
            {
                Scenario_RowIdExport(root, log);
                Scenario_NoRowIdExport(root, log);
                Scenario_EmptyServerCopy(root, log);
                Scenario_UnkeyedAndLocalOnly(root, log);
                Scenario_ServerResultsOnAppended(root, log);
                Scenario_ConcurrentWrites(root, log);
                Scenario_LocalMirrorPush(root, log);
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

        private static string ExportRow(int rowId, int n, string mobile)
        {
            string nid = Nid(n);
            return rowId + ",Client " + n + "," + nid + "," + mobile + ",Street " + n + " Cairo";
        }

        private static string ExportRowNoId(int n, string mobile)
        {
            return "Client " + n + "," + Nid(n) + "," + mobile + ",Street " + n + " Cairo";
        }

        private static void WriteAll(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text, new UTF8Encoding(true));
        }

        private static string Q(string v)
        {
            return "\"" + v.Replace("\"", "\"\"") + "\"";
        }

        // ------------------------------------------------- 1. export with RowId

        private static void Scenario_RowIdExport(string root, Action<string, string> log)
        {
            Console.WriteLine("== export WITH RowId: append 3, report 1 changed, keep RPA results ==");
            string dir = Path.Combine(root, "rowid");
            string docs = Path.Combine(dir, "docs");
            Directory.CreateDirectory(docs);

            StringBuilder export = new StringBuilder();
            export.AppendLine("RowId,Client Name,ID Number,Mobile,Address");
            for (int i = 1; i <= 5; i++) { export.AppendLine(ExportRow(100 + i, i, "0100000000" + i)); }
            string exportPath = Path.Combine(dir, "customer_kyc.csv");
            WriteAll(exportPath, export.ToString());

            string working = KycSheetAdapter.NormalizeToWorkingSheet(exportPath, docs, "1095", log);
            SheetSync.WriteClientStatus(working, Nid(1), "جديد", "NEW", "تصنيف يدوي");
            SheetSync.WriteClientCodes(working, Nid(2), "123456789012", "123456789012");

            StringBuilder server = new StringBuilder();
            server.Append(export.ToString());
            server.AppendLine(ExportRow(101, 1, "0100000000"));
            server.AppendLine(ExportRow(106, 6, "0100000006"));
            server.AppendLine(ExportRow(107, 7, "0100000007"));
            server.AppendLine(ExportRow(108, 8, "0100000008"));
            string serverCopy = Path.Combine(dir, "server.csv");
            WriteAll(serverCopy, server.ToString());

            SheetMergeResult r = SheetMerge.Merge(working, serverCopy, docs, "1095", log);
            Console.WriteLine("  " + r.Summary());
            Check(r.Ok, "merge ok");
            Check(r.ServerRows == 9 && r.LocalRows == 5, "server=9 (5 original + re-sent 101 + 3 new) local=5");
            Check(r.Appended == 3, "appended=3");
            Check(r.Existing == 5, "existing=5");
            Check(r.ChangedOnServer == 1, "changedOnServer=1 (row 101 mobile edited on server)");
            Check(r.LocalOnly == 0 && r.Unkeyed == 0, "localOnly=0 unkeyed=0");
            Check(r.KeyMode == "RowId", "key=RowId");

            List<OrderedDictionary> rows = CsvUtil.ReadCsv(working);
            Check(rows.Count == 8, "working sheet now has 8 rows");
            Check(CsvUtil.Get(rows[0], "Status", "") == "NEW" && CsvUtil.Get(rows[0], "الحالة", "") == "جديد",
                "RPA status on row 1 preserved");
            Check(CsvUtil.Get(rows[1], "CODE12", "") == "123456789012", "RPA CODE12 on row 2 preserved");
            Check(CsvUtil.Get(rows[0], "Mobile", "") == "01000000001", "local mobile kept on changed row 101");
            Check(CsvUtil.Get(rows[5], "RowId", "") == "106" && CsvUtil.Get(rows[5], "NationalId", "") == Nid(6),
                "appended row keeps server RowId 106 and normalised NID");
            Check(CsvUtil.Get(rows[5], "Name", "") == "Client 6" && CsvUtil.Get(rows[5], "Status", "") == "",
                "appended row normalised with empty results");
            Check(SheetSync.ReadHeader(working)[0] == "RowId", "RowId stays the first column");

            SheetMergeResult again = SheetMerge.Merge(working, serverCopy, docs, "1095", log);
            Check(again.Ok && again.Appended == 0 && CsvUtil.ReadCsv(working).Count == 8,
                "second merge is a no-op (idempotent)");
        }

        // ------------------------------------------------ 2. export without RowId

        private static void Scenario_NoRowIdExport(string root, Action<string, string> log)
        {
            Console.WriteLine("== export WITHOUT RowId: keyed by national id, repeated NID not duplicated ==");
            string dir = Path.Combine(root, "norowid");
            string docs = Path.Combine(dir, "docs");
            Directory.CreateDirectory(docs);

            StringBuilder export = new StringBuilder();
            export.AppendLine("Client Name,ID Number,Mobile,Address");
            for (int i = 1; i <= 4; i++) { export.AppendLine(ExportRowNoId(i, "010000000" + i)); }
            string exportPath = Path.Combine(dir, "customer_kyc.csv");
            WriteAll(exportPath, export.ToString());
            string working = KycSheetAdapter.NormalizeToWorkingSheet(exportPath, docs, "1095", log);

            StringBuilder server = new StringBuilder();
            server.Append(export.ToString());
            server.AppendLine(ExportRowNoId(2, "0100000002").Replace("Street 2", "Changed street 2"));
            server.AppendLine(ExportRowNoId(5, "0100000005"));
            server.AppendLine(ExportRowNoId(6, "0100000006"));
            string serverCopy = Path.Combine(dir, "server.csv");
            WriteAll(serverCopy, server.ToString());

            SheetMergeResult r = SheetMerge.Merge(working, serverCopy, docs, "1095", log);
            Console.WriteLine("  " + r.Summary());
            Check(r.Ok, "merge ok");
            Check(r.KeyMode == "NationalId", "key=NationalId");
            Check(r.Appended == 2, "appended=2");
            Check(r.Existing == 4, "existing=4 (repeated NID row counted as existing, not appended)");
            Check(r.ChangedOnServer == 1, "changedOnServer=1 (repeated NID row with edited address)");
            List<OrderedDictionary> rows = CsvUtil.ReadCsv(working);
            Check(rows.Count == 6, "working sheet has 6 rows");
            Check(CsvUtil.Get(rows[4], "RowId", "") == "5" && CsvUtil.Get(rows[5], "RowId", "") == "6",
                "appended rows got the next free RowIds 5, 6");
            Check(CsvUtil.Get(rows[1], "Address", "") == "Street 2 Cairo", "local address kept for NID 2");
        }

        // ------------------------------------------------------ 3. empty server

        private static void Scenario_EmptyServerCopy(string root, Action<string, string> log)
        {
            Console.WriteLine("== empty server copy is NOT a usable reference ==");
            string dir = Path.Combine(root, "empty");
            string docs = Path.Combine(dir, "docs");
            Directory.CreateDirectory(docs);
            StringBuilder export = new StringBuilder();
            export.AppendLine("RowId,Client Name,ID Number,Mobile,Address");
            export.AppendLine(ExportRow(1, 1, "01000000001"));
            string exportPath = Path.Combine(dir, "customer_kyc.csv");
            WriteAll(exportPath, export.ToString());
            string working = KycSheetAdapter.NormalizeToWorkingSheet(exportPath, docs, "1095", log);

            string serverCopy = Path.Combine(dir, "server.csv");
            WriteAll(serverCopy, "RowId,Client Name,ID Number,Mobile,Address\r\n");
            Check(!SheetMerge.HasDataRows(serverCopy), "header-only server copy detected");
            SheetMergeResult r = SheetMerge.Merge(working, serverCopy, docs, "1095", log);
            Check(!r.Ok, "merge refuses an empty server copy");
            Check(CsvUtil.ReadCsv(working).Count == 1, "working sheet untouched");
        }

        // ------------------------------------------- 4. unkeyed + local-only rows

        private static void Scenario_UnkeyedAndLocalOnly(string root, Action<string, string> log)
        {
            Console.WriteLine("== unkeyed server row skipped, local-only row kept ==");
            string dir = Path.Combine(root, "unkeyed");
            string docs = Path.Combine(dir, "docs");
            Directory.CreateDirectory(docs);
            StringBuilder export = new StringBuilder();
            export.AppendLine("RowId,Client Name,ID Number,Mobile,Address");
            for (int i = 1; i <= 4; i++) { export.AppendLine(ExportRow(i, i, "010000000" + i)); }
            string exportPath = Path.Combine(dir, "customer_kyc.csv");
            WriteAll(exportPath, export.ToString());
            string working = KycSheetAdapter.NormalizeToWorkingSheet(exportPath, docs, "1095", log);

            StringBuilder server = new StringBuilder();
            server.AppendLine("RowId,Client Name,ID Number,Mobile,Address");
            server.AppendLine(ExportRow(1, 1, "0100000001"));
            server.AppendLine(ExportRow(2, 2, "0100000002"));
            server.AppendLine(ExportRow(3, 3, "0100000003"));
            server.AppendLine(",,No id here,,Nowhere");
            server.AppendLine(ExportRow(9, 9, "0100000009"));
            string serverCopy = Path.Combine(dir, "server.csv");
            WriteAll(serverCopy, server.ToString());

            SheetMergeResult r = SheetMerge.Merge(working, serverCopy, docs, "1095", log);
            Console.WriteLine("  " + r.Summary());
            Check(r.Ok, "merge ok");
            Check(r.ChangedOnServer == 0, "changedOnServer=0 (rows 1-3 identical on both sides)");
            Check(r.Unkeyed == 1, "unkeyed=1 (row without RowId or NID skipped)");
            Check(r.Appended == 1, "appended=1");
            Check(r.LocalOnly == 1, "localOnly=1 (RowId 4 missing on server, kept)");
            List<OrderedDictionary> rows = CsvUtil.ReadCsv(working);
            Check(rows.Count == 5, "working sheet has 5 rows");
            Check(CsvUtil.Get(rows[3], "RowId", "") == "4", "local-only row 4 still present");
        }

        // ------------------------------------ 5. server-side results on new rows

        private static void Scenario_ServerResultsOnAppended(string root, Action<string, string> log)
        {
            Console.WriteLine("== results another machine wrote on the server survive the append ==");
            string dir = Path.Combine(root, "results");
            string docs = Path.Combine(dir, "docs");
            Directory.CreateDirectory(docs);
            StringBuilder export = new StringBuilder();
            export.AppendLine("RowId,Client Name,ID Number,Mobile,Address,Status,NIN");
            export.AppendLine(ExportRow(1, 1, "01000000001") + ",,");
            string exportPath = Path.Combine(dir, "customer_kyc.csv");
            WriteAll(exportPath, export.ToString());
            string working = KycSheetAdapter.NormalizeToWorkingSheet(exportPath, docs, "1095", log);

            StringBuilder server = new StringBuilder();
            server.AppendLine(export.ToString().TrimEnd('\r', '\n'));
            // Pulled by a sibling machine: Status CODES_PULLED is what makes a row
            // "already processed" for the robot (SheetSync.IsAlreadyProcessed).
            server.AppendLine(ExportRow(2, 2, "01000000002") + ",CODES_PULLED,99887766554433");
            string serverCopy = Path.Combine(dir, "server.csv");
            WriteAll(serverCopy, server.ToString());

            SheetMergeResult r = SheetMerge.Merge(working, serverCopy, docs, "1095", log);
            Check(r.Ok && r.Appended == 1, "appended=1");
            List<OrderedDictionary> rows = CsvUtil.ReadCsv(working);
            Check(CsvUtil.Get(rows[1], "Status", "") == "CODES_PULLED" && CsvUtil.Get(rows[1], "NIN", "") == "99887766554433",
                "appended row carries the server's CODES_PULLED/NIN");
            Check(SheetSync.IsAlreadyProcessed(rows[1]), "appended row is already-processed (CODES_PULLED) for the robot");
        }

        // --------------------------------------------------- 6. concurrent writes

        private static void Scenario_ConcurrentWrites(string root, Action<string, string> log)
        {
            Console.WriteLine("== status writes from one thread while merges append from another ==");
            string dir = Path.Combine(root, "concurrent");
            string docs = Path.Combine(dir, "docs");
            Directory.CreateDirectory(docs);
            const int Base = 60;
            StringBuilder export = new StringBuilder();
            export.AppendLine("RowId,Client Name,ID Number,Mobile,Address");
            for (int i = 1; i <= Base; i++) { export.AppendLine(ExportRow(i, i, "01000000" + i.ToString("000"))); }
            string exportPath = Path.Combine(dir, "customer_kyc.csv");
            WriteAll(exportPath, export.ToString());
            string working = KycSheetAdapter.NormalizeToWorkingSheet(exportPath, docs, "1095", log);

            const int Extra = 40;
            Exception writerError = null;
            Thread writer = new Thread(delegate()
            {
                try
                {
                    for (int i = 1; i <= Base; i++)
                    {
                        SheetSync.WriteClientStatus(working, Nid(i), "جديد", "NEW", "run " + i);
                    }
                }
                catch (Exception ex) { writerError = ex; }
            });
            writer.Start();

            int appendedTotal = 0;
            for (int round = 1; round <= Extra; round++)
            {
                StringBuilder server = new StringBuilder();
                server.Append(export.ToString());
                for (int k = 1; k <= round; k++) { server.AppendLine(ExportRow(Base + k, Base + k, "01000000" + (Base + k).ToString("000"))); }
                string serverCopy = Path.Combine(dir, "server.csv");
                WriteAll(serverCopy, server.ToString());
                SheetMergeResult r = SheetMerge.Merge(working, serverCopy, docs, "1095", log);
                if (!r.Ok) { Fail("round " + round + " merge failed: " + r.Note); break; }
                appendedTotal += r.Appended;
                Thread.Sleep(2);
            }
            writer.Join();
            Check(writerError == null, "status writer finished without error" + (writerError != null ? " — " + writerError.Message : ""));
            Check(appendedTotal == Extra, "appended total=" + appendedTotal + " (expected " + Extra + ")");
            List<OrderedDictionary> rows = CsvUtil.ReadCsv(working);
            Check(rows.Count == Base + Extra, "sheet has " + rows.Count + " rows (expected " + (Base + Extra) + ")");
            int withStatus = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                if (CsvUtil.Get(rows[i], "Status", "") == "NEW") { withStatus++; }
            }
            Check(withStatus == Base, "all " + Base + " base rows carry their status (got " + withStatus + ")");
        }

        // ------------------------------------------- 7. local-mirror push end to end

        private static void Scenario_LocalMirrorPush(string root, Action<string, string> log)
        {
            Console.WriteLine("== local mirror: export appends rows mid-session, push carries them ==");
            string dir = Path.Combine(root, "mirror");
            string inbox = Path.Combine(dir, "inbox");
            Directory.CreateDirectory(inbox);
            StringBuilder export = new StringBuilder();
            export.AppendLine("RowId,Client Name,ID Number,Mobile,Address");
            for (int i = 1; i <= 3; i++) { export.AppendLine(ExportRow(i, i, "0100000000" + i)); }
            string inboxSheet = Path.Combine(inbox, "customer_kyc.csv");
            WriteAll(inboxSheet, export.ToString());

            BotConfig cfg = new BotConfig();
            cfg.BaseDir = Path.Combine(dir, "base");
            cfg.SftpOfflineMode = true;
            cfg.SftpLocalRoot = dir;
            Directory.CreateDirectory(cfg.BaseDir);

            SftpSyncResult sync = SftpInbox.Sync(cfg, log);
            Check(sync.Ok, "offline sync ok (" + sync.Mode + ")");
            string working = KycSheetAdapter.NormalizeToWorkingSheet(sync.SheetPath, cfg.ScansRoot, "1095", log);
            SheetSync.WriteClientStatus(working, Nid(1), "جديد", "NEW", "classified");

            // The export adds two clients while the session runs.
            StringBuilder grown = new StringBuilder();
            grown.Append(export.ToString());
            grown.AppendLine(ExportRow(4, 4, "01000000004"));
            grown.AppendLine(ExportRow(5, 5, "01000000005"));
            WriteAll(inboxSheet, grown.ToString());

            SftpInbox.PushSheetToInbox(cfg, working, log);

            List<OrderedDictionary> mirrorRows = CsvUtil.ReadCsv(inboxSheet);
            Check(mirrorRows.Count == 5, "inbox sheet after push has 5 rows (got " + mirrorRows.Count + ")");
            Check(CsvUtil.Get(mirrorRows[0], "Status", "") == "NEW", "inbox sheet carries the RPA status");
            Check(CsvUtil.Get(mirrorRows[4], "RowId", "") == "5" && CsvUtil.Get(mirrorRows[4], "NationalId", "") == Nid(5),
                "inbox sheet carries the export's appended row 5");
            Check(SftpInbox.LastRefreshAt > DateTime.MinValue, "refresh timestamp recorded");

            SftpInbox.StartPeriodicRefresh(cfg, log);
            Check(SftpInbox.LastRefreshAt > DateTime.MinValue, "timer start accepted in local-mirror mode");
            SftpInbox.StopPeriodicRefresh();
        }
    }
}
