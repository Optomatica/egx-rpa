// =============================================================================
//  SheetPurge.cs - remove DELIVERED «سحب أكواد» / CODES_PULLED rows from the sheet
//  and their {NID} document folders.
//
//  The sync inventories and re-fetches the documents of every NID the sheet lists and
//  every status write rewrites the whole sheet, so a sheet that keeps its whole history
//  costs time in proportion to rows nobody will ever touch again. This is the one
//  place the RPA deletes rows — on request, and only what is finished on BOTH sides:
//    • the server's rows are fetched and merged FIRST (nothing new is ever lost);
//    • a pulled row goes only when the freshly fetched server copy carries it as
//      CODES_PULLED with the same CODE12 and it was pulled at least
//      Settings.PurgeMinAgeDays ago — a result the consumer may not have read back
//      yet, or one this machine has not delivered, stays;
//    • the trimmed sheet goes out through SftpInbox.PushSheetToInbox; unless that
//      reports the server copy updated, the backup is swapped back in;
//    • the <docsRoot>\{NID} folders of the removed rows (and NID folders no row
//      claims any more) are deleted locally and, in SFTP mode, on the server —
//      whatever the remote pass could not prove is retried by the next purge;
//    • state\purged-rows.csv is the audit trail AND that retry list.
//  Two steps: Plan() fetches, classifies and changes nothing but the fetch's append;
//  Execute() needs the operator's yes on the counts.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Text;

namespace RbaCore
{
    // What a purge WOULD do — built by SheetPurge.Plan, shown to the operator, then
    // either executed (SheetPurge.Execute) or released.
    public sealed class PurgePlan : IDisposable
    {
        public bool Ok;
        public string Note = "";
        public string WorkingSheet = "";
        public string DocsRoot = "";
        public int MinAgeDays;
        // Rows on the working sheet after the server's were merged in.
        public int RowsBefore;
        public int ServerRowsAppended;
        public int RemovableRows;
        // Pulled rows kept: not on the server as CODES_PULLED with the same CODE12.
        public int UndeliveredRows;
        // Pulled rows kept: pulled less than MinAgeDays ago / no usable timestamp.
        public int TooRecentRows;
        public int UnknownAgeRows;
        // Pulled rows kept: neither RowId nor a usable national id.
        public int UnkeyedRows;
        public int KeptRows;
        // {NID} folders of earlier purges the remote pass left (retried).
        public int RetryRemoteNids;
        public List<string> LocalFolders = new List<string>();
        public List<string> OrphanFolders = new List<string>();
        public int RemoteNids;

        internal bool RemoteMode;
        // The fetched server copy, in its temp folder — released by the plan.
        internal string ServerCopyPath = "";
        // "R:<RowId>" (else "N:<nid>") of every removable row.
        internal HashSet<string> RemovableKeys = new HashSet<string>(StringComparer.Ordinal);

        // Delete the kept server copy. Safe to call twice.
        public void Release()
        {
            if (string.IsNullOrEmpty(ServerCopyPath)) { return; }
            try
            {
                string dir = Path.GetDirectoryName(ServerCopyPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) { Directory.Delete(dir, true); }
            }
            catch { }
            ServerCopyPath = "";
        }

        public void Dispose() { Release(); }
    }

    public class PurgeResult
    {
        public bool Ok;
        public string Note = "";
        public string WorkingSheet = "";
        public int RowsBefore;
        public int RowsAfter;
        public int RemovedRows;
        public int ServerRowsAppended;
        public int UndeliveredRows;
        public int TooRecentRows;
        public int UnknownAgeRows;
        public int UnkeyedRows;
        // The server copy holds the trimmed sheet (or nothing needed changing).
        public bool Delivered;
        // The push did not deliver: the pre-purge sheet was restored.
        public bool RolledBack;
        // The operator stopped it; remote leftovers are retried next time.
        public bool Stopped;
        public string BackupPath = "";
        public string AuditPath = "";
        public int LocalFoldersDeleted;
        public int LocalFolderFailures;
        public int OrphanFoldersDeleted;
        public int OrphanFolderFailures;
        public bool RemoteAttempted;
        public int RemoteNids;
        public int RemoteNidsWithFiles;
        public int RemoteFilesDeleted;
        public int RemoteNidsOk;
        public int RemoteNidsRemaining;
        public int RemoteNidsPending;
    }

    public static class SheetPurge
    {
        public const string AuditFileName = "purged-rows.csv";
        public static readonly string[] AuditColumns = new string[] {
            "PurgeAt", "RowId", "NationalId", "Name", "NIN", "CODE12", "PulledAt", "RemoteDocs", "LocalDocs"
        };
        public const string DocsPending = "pending";
        public const string DocsOk = "ok";
        public const string DocsPartial = "partial";
        public const string DocsFailed = "failed";
        public const string DocsNone = "none";

        private const int MaxLoggedKeys = 5;
        private const int KeepBackups = 2;

        // ---- step 1: fetch + classify --------------------------------------------

        public static PurgePlan Plan(BotConfig cfg, Action<string, string> log)
        {
            if (log == null) { log = delegate(string m, string l) { }; }
            PurgePlan p = new PurgePlan();
            if (cfg == null) { p.Note = "missing config"; return p; }
            p.RemoteMode = SftpInbox.UsesRemoteCli(cfg);
            // Floor of 1 day, whatever reached us: configs under 1 are refused at load
            // (BotConfig / MappingBundle), this covers a value set in memory directly.
            p.MinAgeDays = Math.Max(1, cfg.Settings != null ? cfg.Settings.PurgeMinAgeDays : BotSettings.DefaultPurgeMinAgeDays);
            try
            {
                p.WorkingSheet = ResolveWorkingSheet(cfg);
                if (string.IsNullOrEmpty(p.WorkingSheet))
                {
                    p.Note = "لا يوجد شيت جاهز — شغّل «استعلام / المرور على الشيت» أولاً";
                    log("purge: no working sheet — " + p.Note, "WARN");
                    return p;
                }
                p.DocsRoot = ResolveDocsRoot(cfg);
                log("=== تنظيف الصفوف المسحوبة: جلب نسخة الخادم أولاً ===", "INFO");
                string serverCopy;
                SheetMergeResult merge = SftpInbox.RefreshFromServer(
                    cfg, p.WorkingSheet, log, "purge", null, true, out serverCopy);
                p.ServerRowsAppended = merge != null ? merge.Appended : 0;
                if (merge == null || !merge.Ok)
                {
                    p.Note = "لم يتم التنظيف — تعذر جلب نسخة الخادم من «customer_kyc.csv» فلا يمكن " +
                             "التأكد من الصفوف (انظر «sheet refresh (purge)» في السجل). لم يُحذف شيء.";
                    log("purge: server copy not fetched — nothing removed", "WARN");
                    p.ServerCopyPath = serverCopy ?? "";
                    p.Release();
                    return p;
                }
                p.ServerCopyPath = serverCopy ?? "";
                Classify(cfg, p, log);
                return p;
            }
            catch (Exception ex)
            {
                p.Ok = false;
                p.Note = "تعذر تجهيز التنظيف: " + ex.Message;
                log("purge plan failed: " + ex.Message, "ERROR");
                p.Release();
                return p;
            }
        }

        private static void Classify(BotConfig cfg, PurgePlan p, Action<string, string> log)
        {
            List<OrderedDictionary> rows;
            lock (SheetSync.SheetLock) { rows = CsvUtil.ReadCsv(p.WorkingSheet); }
            p.RowsBefore = rows.Count;

            // The server's rows under the merge's keys (RowId first, then national id).
            List<OrderedDictionary> server = null;
            bool serverHasRowId = false;
            Dictionary<string, int> serverIndex =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(p.ServerCopyPath) && File.Exists(p.ServerCopyPath))
            {
                server = CsvUtil.ReadCsv(p.ServerCopyPath);
                serverHasRowId = SheetMerge.HeaderHasRowId(p.ServerCopyPath);
                for (int i = 0; i < server.Count; i++)
                {
                    string rid = KycSheetAdapter.ExportRowId(server[i]).Trim();
                    if (rid.Length > 0) { SheetMerge.Register(serverIndex, "R:" + rid, i); }
                    string snid = KycSheetAdapter.ExportNationalId(server[i]);
                    if (snid.Length >= 10) { SheetMerge.Register(serverIndex, "N:" + snid, i); }
                }
            }

            DateTime cutoff = DateTime.Now.AddDays(-Math.Max(0, p.MinAgeDays));
            int logged = 0;
            HashSet<string> removedNids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> allNids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> keptNids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rows.Count; i++)
            {
                OrderedDictionary row = rows[i];
                string nid = KycSheetAdapter.ExportNationalId(row);
                if (nid.Length >= 10) { allNids.Add(nid); }
                if (!SheetSync.IsAlreadyProcessed(row))
                {
                    // Never touched — its folder stays.
                    if (nid.Length >= 10) { keptNids.Add(nid); }
                    continue;
                }

                string why;
                if (!IsDelivered(row, server, serverHasRowId, serverIndex, out why))
                {
                    p.UndeliveredRows++;
                    LogKept(log, ref logged, "kept pulled row — ", row, why);
                }
                else
                {
                    DateTime? pulledAt = ReadStamp(CsvUtil.Get(row, "LastUpdated", "آخر تحديث"));
                    if (!pulledAt.HasValue)
                    {
                        p.UnknownAgeRows++;
                        LogKept(log, ref logged, "kept pulled row — ", row, "no pull timestamp");
                    }
                    else if (pulledAt.Value > cutoff)
                    {
                        p.TooRecentRows++;
                        LogKept(log, ref logged, "kept pulled row — ", row, "pulled " +
                            pulledAt.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        string key = RowKey(row);
                        if (key.Length == 0)
                        {
                            p.UnkeyedRows++;
                            LogKept(log, ref logged, "kept pulled row — ", row, "no RowId / national id");
                        }
                        else
                        {
                            p.RemovableKeys.Add(key);
                            p.RemovableRows++;
                            if (nid.Length >= 10) { removedNids.Add(nid); }
                            continue;
                        }
                    }
                }
                // Every kept row keeps its NID's folder alive — including a non-pulled row
                // that shares a RowId with a removed one.
                if (nid.Length >= 10) { keptNids.Add(nid); }
            }
            p.KeptRows = p.RowsBefore - p.RemovableRows;

            // A repeated NID is one client: its folder goes only when no kept row shares it.
            List<string> folderNids = new List<string>();
            foreach (string nid in removedNids)
            {
                if (!keptNids.Contains(nid)) { folderNids.Add(nid); }
            }

            if (!string.IsNullOrEmpty(p.DocsRoot))
            {
                for (int i = 0; i < folderNids.Count; i++)
                {
                    string top = Path.Combine(p.DocsRoot, folderNids[i]);
                    if (Directory.Exists(top)) { p.LocalFolders.Add(top); }
                }
                p.OrphanFolders.AddRange(FindOrphanFolders(p.DocsRoot, allNids));
            }

            if (p.RemoteMode)
            {
                List<string> remote = new List<string>(folderNids);
                List<OrderedDictionary> audit = LoadAudit(AuditPath(cfg));
                HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string nid in remote) { known.Add(nid); }
                for (int i = 0; i < audit.Count; i++)
                {
                    string st = CsvUtil.Get(audit[i], "RemoteDocs", "");
                    string nid = KycSheetAdapter.DigitsOnly(CsvUtil.Get(audit[i], "NationalId", ""));
                    if (nid.Length < 10) { continue; }
                    if ((st == DocsPending || st == DocsPartial) && known.Add(nid))
                    {
                        remote.Add(nid);
                        p.RetryRemoteNids++;
                    }
                }
                p.RemoteNids = remote.Count;
            }

            log("purge plan: rows=" + p.RowsBefore + " newFromServer=" + p.ServerRowsAppended +
                " removable=" + p.RemovableRows + " (minAgeDays=" + p.MinAgeDays + ")" +
                " kept: undelivered=" + p.UndeliveredRows + " tooRecent=" + p.TooRecentRows +
                " noTimestamp=" + p.UnknownAgeRows + " unkeyed=" + p.UnkeyedRows +
                " | localFolders=" + p.LocalFolders.Count + " orphans=" + p.OrphanFolders.Count +
                " | remoteNids=" + p.RemoteNids + " (retry " + p.RetryRemoteNids + ")" +
                " docsRoot=" + (p.DocsRoot.Length > 0 ? p.DocsRoot : "(none)"), "INFO");
            p.Ok = true;
            p.Note = "plan ready";
        }

        // A pulled row is delivered when the server copy carries it as CODES_PULLED with
        // the same CODE12. Without a second copy (the working sheet IS the inbox sheet)
        // everything on it is on the server by definition.
        internal static bool IsDelivered(
            OrderedDictionary row,
            List<OrderedDictionary> server,
            bool serverHasRowId,
            Dictionary<string, int> serverIndex,
            out string why)
        {
            why = "";
            if (server == null) { return true; }
            int at;
            if (!SheetMerge.FindLocal(serverIndex, row, serverHasRowId, out at))
            {
                why = "not on the server yet";
                return false;
            }
            if (!SheetSync.IsAlreadyProcessed(server[at]))
            {
                why = "server row is not CODES_PULLED";
                return false;
            }
            string mine = KycSheetAdapter.DigitsOnly(CsvUtil.Get(row, "CODE12", "كود 12"));
            string theirs = KycSheetAdapter.DigitsOnly(CsvUtil.Get(server[at], "CODE12", "كود 12"));
            if (!string.Equals(mine, theirs, StringComparison.Ordinal))
            {
                why = "server CODE12 differs";
                return false;
            }
            return true;
        }

        // "R:<RowId>" when the row has one, else "N:<nid>", else "".
        internal static string RowKey(OrderedDictionary row)
        {
            if (row == null) { return ""; }
            string rid = CsvUtil.Get(row, KycSheetAdapter.RowIdColumn, "").Trim();
            if (rid.Length > 0) { return "R:" + rid; }
            string nid = KycSheetAdapter.ExportNationalId(row);
            if (nid.Length >= 10) { return "N:" + nid; }
            return "";
        }

        // ---- step 2: trim, delete, push (or roll back) ---------------------------

        public static PurgeResult Execute(
            PurgePlan plan, BotConfig cfg, Action<string, string> log, Func<bool> isCancelled)
        {
            if (log == null) { log = delegate(string m, string l) { }; }
            PurgeResult r = new PurgeResult();
            if (plan == null) { r.Note = "no plan"; return r; }
            r.WorkingSheet = plan.WorkingSheet;
            r.ServerRowsAppended = plan.ServerRowsAppended;
            r.UndeliveredRows = plan.UndeliveredRows;
            r.TooRecentRows = plan.TooRecentRows;
            r.UnknownAgeRows = plan.UnknownAgeRows;
            r.UnkeyedRows = plan.UnkeyedRows;
            r.RemoteAttempted = plan.RemoteMode;
            r.RemoteNids = plan.RemoteNids;
            r.RowsBefore = plan.RowsBefore;
            r.RowsAfter = plan.RowsBefore;
            if (!plan.Ok) { r.Note = plan.Note; plan.Release(); return r; }
            if (cfg == null) { r.Note = "missing config"; return r; }
            try
            {
                return ExecuteLocked(plan, cfg, log, isCancelled, r);
            }
            catch (Exception ex)
            {
                r.Ok = false;
                r.Note = "توقف التنظيف: " + ex.Message;
                log("purge failed: " + ex.Message, "ERROR");
                return r;
            }
            finally
            {
                plan.Release();
            }
        }

        private static PurgeResult ExecuteLocked(
            PurgePlan plan, BotConfig cfg, Action<string, string> log, Func<bool> isCancelled, PurgeResult r)
        {
            string sheet = plan.WorkingSheet;
            r.AuditPath = AuditPath(cfg);
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            List<OrderedDictionary> removed = new List<OrderedDictionary>();
            List<string> orphanFolders = new List<string>();
            // A backup exists = the sheet was (or may have been) rewritten.
            bool trimmed = false;
            string failure = "";

            try
            {
                // 1) backup, then trim under the sheet lock: re-read the sheet and drop the
                //    plan's keys, so exactly what leaves is what gets audited.
                if (plan.RemovableKeys.Count > 0)
                {
                    r.BackupPath = sheet + ".bak-purge-" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    File.Copy(sheet, r.BackupPath, true);
                    removed = TrimSheet(plan, sheet, r);
                    trimmed = true;
                    log("purge: sheet " + r.RowsBefore + " → " + r.RowsAfter + " rows (" + r.RemovedRows +
                        " removed; backup " + Path.GetFileName(r.BackupPath) + ")", "OK");
                    AppendAudit(r.AuditPath, removed, stamp, plan.RemoteMode);
                }
                else
                {
                    log("purge: no row to remove — sheet unchanged", "INFO");
                }

                // Which NIDs no kept row needs any more (a repeated NID is one client).
                HashSet<string> kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                List<OrderedDictionary> current;
                lock (SheetSync.SheetLock) { current = CsvUtil.ReadCsv(sheet); }
                for (int i = 0; i < current.Count; i++)
                {
                    string nid = KycSheetAdapter.ExportNationalId(current[i]);
                    if (nid.Length >= 10) { kept.Add(nid); }
                }
                List<string> folderNids = new List<string>();
                for (int i = 0; i < removed.Count; i++)
                {
                    string nid = KycSheetAdapter.ExportNationalId(removed[i]);
                    if (nid.Length >= 10 && !kept.Contains(nid) && !folderNids.Contains(nid)) { folderNids.Add(nid); }
                }
                if (!string.IsNullOrEmpty(plan.DocsRoot))
                {
                    orphanFolders.AddRange(FindOrphanFolders(plan.DocsRoot, kept));
                }

                // 2) remote {NID} folders — before the push, so a push that fails leaves a
                //    purge the next attempt simply repeats (rows back, folders retried).
                if (plan.RemoteMode)
                {
                    List<string> remoteNids = new List<string>(folderNids);
                    HashSet<string> want = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string nid in remoteNids) { want.Add(nid); }
                    List<OrderedDictionary> audit = LoadAudit(r.AuditPath);
                    for (int i = 0; i < audit.Count; i++)
                    {
                        string st = CsvUtil.Get(audit[i], "RemoteDocs", "");
                        string nid = KycSheetAdapter.DigitsOnly(CsvUtil.Get(audit[i], "NationalId", ""));
                        if (nid.Length >= 10 && (st == DocsPending || st == DocsPartial) && want.Add(nid))
                        {
                            remoteNids.Add(nid);
                        }
                    }
                    r.RemoteNids = remoteNids.Count;
                    if (remoteNids.Count > 0)
                    {
                        log("purge: remote {NID} folders to delete=" + remoteNids.Count +
                            " (inventory → rm → rmdir → verify)", "INFO");
                        RemoteDocsDeleteResult d = SftpInbox.DeleteRemoteDocTrees(cfg, remoteNids, log, isCancelled);
                        r.RemoteNidsWithFiles = d.NidsWithFiles;
                        r.RemoteFilesDeleted = d.FilesDeleted;
                        r.RemoteNidsRemaining = d.Remaining.Count;
                        r.RemoteNidsPending = d.Pending.Count;
                        r.RemoteNidsOk = d.NidsOk;
                        r.Stopped = IsStopped(isCancelled);
                        UpdateAudit(r.AuditPath, "RemoteDocs", d.Remaining, DocsPartial);
                        UpdateAudit(r.AuditPath, "RemoteDocs", Minus(remoteNids, d.Remaining, d.Pending), DocsOk);
                    }
                    else
                    {
                        log("purge: no remote {NID} folder to delete", "INFO");
                    }
                }

                // 3) out to the server — through the same gate as every other push, naming
                //    the removed rows so its before-push merge does not append them back
                //    from the server copy they are about to leave.
                if (trimmed)
                {
                    SheetPushResult push = SftpInbox.PushSheetToInbox(cfg, sheet, log, SkipKeys(removed));
                    r.Delivered = push != null && push.Delivered;
                    if (!r.Delivered) { failure = push != null && push.Note.Length > 0 ? push.Note : "push failed"; }
                }
                else
                {
                    r.Delivered = true;
                }
            }
            catch (Exception ex)
            {
                // Nothing was rewritten: report and leave everything alone.
                if (r.BackupPath.Length == 0) { throw; }
                trimmed = true;
                failure = ex.Message;
                log("purge: failed after trimming — " + ex.Message, "ERROR");
            }

            // 4) not delivered: the sheet goes back to what it was, everywhere.
            if (trimmed && !r.Delivered)
            {
                Rollback(plan, cfg, r, stamp, failure, log);
                return r;
            }

            // 5) local folders, now that the sheet and the server agree.
            try
            {
                if (!string.IsNullOrEmpty(plan.DocsRoot))
                {
                    List<string> folderNids = new List<string>();
                    for (int i = 0; i < removed.Count; i++)
                    {
                        string nid = KycSheetAdapter.ExportNationalId(removed[i]);
                        if (nid.Length >= 10 && !folderNids.Contains(nid)) { folderNids.Add(nid); }
                    }
                    DeleteLocalFolders(plan.DocsRoot, folderNids, log, r);
                    DeleteExactFolders(orphanFolders, log, r);
                    SettleLocalAudit(r.AuditPath, plan.DocsRoot);
                }
                else
                {
                    log("purge: no docs root configured — local {NID} folders left as they are", "WARN");
                    SettleLocalAudit(r.AuditPath, "");
                }
            }
            catch (Exception ex)
            {
                log("purge: local folder cleanup failed: " + ex.Message, "WARN");
            }
            if (trimmed) { PruneBackups(sheet, log); }

            r.Ok = true;
            StringBuilder sb = new StringBuilder();
            sb.Append("تم التنظيف: حُذف " + r.RemovedRows + " صف (" + r.RowsBefore + " → " + r.RowsAfter +
                      ")، مجلدات محلية " + (r.LocalFoldersDeleted + r.OrphanFoldersDeleted));
            if (plan.RemoteMode && r.RemoteAttempted && r.RemoteNids > 0)
            {
                sb.Append("، مجلدات الخادم " + r.RemoteNidsOk + "/" + r.RemoteNids);
                if (r.RemoteNidsRemaining + r.RemoteNidsPending > 0)
                {
                    sb.Append(" (متبقٍ " + (r.RemoteNidsRemaining + r.RemoteNidsPending) + " يُعاد في التنظيف القادم)");
                }
            }
            if (r.LocalFolderFailures + r.OrphanFolderFailures > 0)
            {
                sb.Append(" — تعذر حذف " + (r.LocalFolderFailures + r.OrphanFolderFailures) + " مجلد محلي");
            }
            if (r.Stopped) { sb.Append(" — أُوقف مبكراً"); }
            r.Note = sb.ToString();
            log("purge done — " + r.Note, r.Stopped ? "WARN" : "OK");
            return r;
        }

        // Remove the plan's keys from the sheet. Returns exactly the rows that left.
        private static List<OrderedDictionary> TrimSheet(PurgePlan plan, string sheet, PurgeResult r)
        {
            lock (SheetSync.SheetLock)
            {
                List<OrderedDictionary> rows = CsvUtil.ReadCsv(sheet);
                List<OrderedDictionary> kept = new List<OrderedDictionary>();
                List<OrderedDictionary> removed = new List<OrderedDictionary>();
                for (int i = 0; i < rows.Count; i++)
                {
                    string key = RowKey(rows[i]);
                    // Key AND status: a duplicate RowId on a row that is not pulled stays.
                    if (key.Length > 0 && plan.RemovableKeys.Contains(key) && SheetSync.IsAlreadyProcessed(rows[i]))
                    {
                        removed.Add(rows[i]);
                    }
                    else
                    {
                        kept.Add(rows[i]);
                    }
                }
                r.RowsBefore = rows.Count;
                r.RowsAfter = kept.Count;
                r.RemovedRows = removed.Count;
                if (removed.Count == 0) { return removed; }

                // Same column order as every other write: RowId first, then the sheet's own.
                string[] header = SheetSync.ReadHeader(sheet);
                List<string> columns = new List<string>();
                columns.Add(KycSheetAdapter.RowIdColumn);
                for (int i = 0; i < header.Length; i++)
                {
                    if (!string.Equals(header[i], KycSheetAdapter.RowIdColumn, StringComparison.OrdinalIgnoreCase))
                    {
                        columns.Add(header[i]);
                    }
                }
                SheetSync.PersistCsv(sheet, columns.ToArray(), kept);
                int written = CsvUtil.ReadCsv(sheet).Count;
                if (written != kept.Count)
                {
                    throw new Exception("trimmed sheet not written — rows on disk=" + written +
                        " expected=" + kept.Count);
                }
                return removed;
            }
        }

        // "R:<RowId>" and "N:<nid>" of every removed row — what the purge's push tells the
        // before-push merge not to append back (SheetMerge.Merge).
        internal static HashSet<string> SkipKeys(List<OrderedDictionary> removed)
        {
            HashSet<string> keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < removed.Count; i++)
            {
                string key = RowKey(removed[i]);
                if (key.Length > 0) { keys.Add(key); }
                string nid = KycSheetAdapter.ExportNationalId(removed[i]);
                if (nid.Length >= 10) { keys.Add("N:" + nid); }
            }
            return keys;
        }

        // Put the pre-purge sheet back, drop this run's audit rows, and let the push copy
        // the restored sheet to every place the trimmed one reached.
        private static void Rollback(
            PurgePlan plan, BotConfig cfg, PurgeResult r, string stamp, string failure, Action<string, string> log)
        {
            r.Delivered = false;
            r.Ok = false;
            try
            {
                string tmp = plan.WorkingSheet + ".restore";
                lock (SheetSync.SheetLock)
                {
                    File.Copy(r.BackupPath, tmp, true);
                    SheetSync.ReplaceWithRetry(tmp, plan.WorkingSheet);
                }
                RemoveAuditRows(r.AuditPath, stamp);
                r.RolledBack = true;
                r.RowsAfter = r.RowsBefore;
                r.RemovedRows = 0;
                log("purge: ROLLED BACK — the sheet is as it was (backup kept: " +
                    Path.GetFileName(r.BackupPath) + ")", "WARN");
            }
            catch (Exception ex)
            {
                r.RolledBack = false;
                log("purge: RESTORE FAILED — " + ex.Message + " — the pre-purge sheet is " +
                    r.BackupPath, "ERROR");
                r.Note = "تعذر إعادة الشيت بعد فشل الرفع: " + ex.Message + " — النسخة الاحتياطية: " + r.BackupPath;
                return;
            }
            try
            {
                // Mirror copies may already hold the trimmed sheet: put the restored one
                // there too. The server itself never received the trimmed sheet.
                SheetPushResult again = SftpInbox.PushSheetToInbox(cfg, plan.WorkingSheet, log);
                log("purge: restored sheet re-pushed — delivered=" + (again != null && again.Delivered) +
                    (again != null && again.Note.Length > 0 ? " (" + again.Note + ")" : ""), "INFO");
            }
            catch (Exception ex)
            {
                log("purge: restored sheet not re-pushed: " + ex.Message, "WARN");
            }
            r.Note = "لم يتم الحذف — الشيت لم يصل إلى الخادم (" + failure +
                     ") فأُعيد كما كان ولم تُحذف أي مجلدات. أصلح مزامنة SFTP ثم أعد المحاولة.";
            log("purge: not delivered — " + failure, "ERROR");
        }

        // ---- local {NID} folders ---------------------------------------------------

        // <docsRoot>\{NID} plus the nested leftovers the pull's flatten step leaves
        // (<docsRoot>\kyc-imports\{NID}, <docsRoot>\docs\{NID}).
        internal static List<string> NidFolderCandidates(string docsRoot, string nid)
        {
            List<string> paths = new List<string>();
            if (string.IsNullOrEmpty(docsRoot) || !IsNid(nid)) { return paths; }
            paths.Add(Path.Combine(docsRoot, nid));
            paths.Add(Path.Combine(docsRoot, "kyc-imports", nid));
            paths.Add(Path.Combine(docsRoot, SftpInbox.DocsRelative, nid));
            return paths;
        }

        // Folders named like a national id, holding document images (or nothing at all),
        // that no row of the sheet claims any more.
        internal static List<string> FindOrphanFolders(string docsRoot, HashSet<string> claimedNids)
        {
            List<string> found = new List<string>();
            if (!IsSafeDocsRoot(docsRoot)) { return found; }
            CollectOrphans(docsRoot, claimedNids, found);
            CollectOrphans(Path.Combine(docsRoot, "kyc-imports"), claimedNids, found);
            CollectOrphans(Path.Combine(docsRoot, SftpInbox.DocsRelative), claimedNids, found);
            return found;
        }

        private static void CollectOrphans(string parent, HashSet<string> claimedNids, List<string> found)
        {
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) { return; }
            string[] dirs;
            try { dirs = Directory.GetDirectories(parent); }
            catch { return; }
            for (int i = 0; i < dirs.Length; i++)
            {
                string name = Path.GetFileName(dirs[i]).Trim();
                if (!IsNid(name) || claimedNids.Contains(name)) { continue; }
                if (!LooksLikeClientDocsFolder(dirs[i])) { continue; }
                if (!found.Contains(dirs[i])) { found.Add(dirs[i]); }
            }
        }

        // A folder named like a client's: at least one document image at its top level,
        // or no file at all. A folder holding only other files is not ours to judge.
        private static bool LooksLikeClientDocsFolder(string dir)
        {
            try
            {
                string[] files = Directory.GetFiles(dir);
                if (files.Length == 0) { return true; }
                for (int i = 0; i < files.Length; i++)
                {
                    if (IsImageName(Path.GetFileName(files[i]))) { return true; }
                }
            }
            catch { }
            return false;
        }

        // Digits only, ten or more: the folder name the pull creates for a client.
        internal static bool IsNid(string name)
        {
            if (string.IsNullOrEmpty(name)) { return false; }
            string t = name.Trim();
            if (t.Length < 10) { return false; }
            for (int i = 0; i < t.Length; i++)
            {
                if (t[i] < '0' || t[i] > '9') { return false; }
            }
            return true;
        }

        private static bool IsImageName(string name)
        {
            if (string.IsNullOrEmpty(name)) { return false; }
            string ext = Path.GetExtension(name).ToLowerInvariant();
            return ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".jfif" || ext == ".tif" ||
                   ext == ".tiff" || ext == ".bmp" || ext == ".gif" || ext == ".pdf" || ext == ".webp" ||
                   ext == ".heic" || ext == ".heif";
        }

        // Never a filesystem root, never a path that does not exist.
        internal static bool IsSafeDocsRoot(string docsRoot)
        {
            if (string.IsNullOrWhiteSpace(docsRoot) || !Directory.Exists(docsRoot)) { return false; }
            try
            {
                string full = Path.GetFullPath(docsRoot).TrimEnd('\\', '/');
                string root = Path.GetPathRoot(full).TrimEnd('\\', '/');
                return full.Length > root.Length;
            }
            catch { return false; }
        }

        // Delete every existing {NID} folder of «nids» under the docs root (top level and
        // the two nested leftovers). Counts into «r».
        private static void DeleteLocalFolders(string docsRoot, List<string> nids, Action<string, string> log, PurgeResult r)
        {
            if (nids.Count == 0) { return; }
            if (!IsSafeDocsRoot(docsRoot))
            {
                r.LocalFolderFailures += nids.Count;
                log("purge: docs root unusable — " + nids.Count + " local {NID} folders not deleted (" +
                    docsRoot + ")", "WARN");
                return;
            }
            int deleted = 0;
            int failed = 0;
            int missing = 0;
            for (int i = 0; i < nids.Count; i++)
            {
                List<string> paths = NidFolderCandidates(docsRoot, nids[i]);
                bool any = false;
                bool failedOne = false;
                for (int k = 0; k < paths.Count; k++)
                {
                    if (!Directory.Exists(paths[k])) { continue; }
                    any = true;
                    if (DeleteFolder(paths[k], log)) { deleted++; } else { failedOne = true; }
                }
                if (!any) { missing++; }
                else if (failedOne) { failed++; }
            }
            r.LocalFoldersDeleted += deleted;
            r.LocalFolderFailures += failed;
            log("purge: local {NID} folders deleted=" + deleted + " failed=" + failed + " absent=" + missing +
                " root=" + docsRoot, failed > 0 ? "WARN" : "OK");
        }

        // Delete exactly the folders listed (the orphans), each only if it still looks
        // like a client folder. Counts into «r».
        private static void DeleteExactFolders(List<string> dirs, Action<string, string> log, PurgeResult r)
        {
            if (dirs.Count == 0) { return; }
            for (int i = 0; i < dirs.Count; i++)
            {
                string dir = dirs[i];
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { continue; }
                if (!IsNid(Path.GetFileName(dir)) || !LooksLikeClientDocsFolder(dir)) { continue; }
                if (DeleteFolder(dir, log)) { r.OrphanFoldersDeleted++; }
                else { r.OrphanFolderFailures++; }
            }
            log("purge: orphan {NID} folders deleted=" + r.OrphanFoldersDeleted +
                " failed=" + r.OrphanFolderFailures, r.OrphanFolderFailures > 0 ? "WARN" : "OK");
        }

        private static bool DeleteFolder(string dir, Action<string, string> log)
        {
            try
            {
                Directory.Delete(dir, true);
                return true;
            }
            catch (Exception ex)
            {
                log("purge: could not delete " + dir + " — " + ex.Message, "WARN");
                return false;
            }
        }

        // ---- audit / retry list: state\purged-rows.csv -------------------------------

        public static string AuditPath(BotConfig cfg)
        {
            string dir = cfg != null && !string.IsNullOrEmpty(cfg.StateDir)
                ? cfg.StateDir
                : Path.Combine(cfg != null ? cfg.BaseDir ?? "" : "", "state");
            return Path.Combine(dir, AuditFileName);
        }

        private static List<OrderedDictionary> LoadAudit(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) { return new List<OrderedDictionary>(); }
            try { return CsvUtil.ReadCsv(path); }
            catch { return new List<OrderedDictionary>(); }
        }

        private static OrderedDictionary AuditRow(OrderedDictionary sheetRow, string stamp, bool remoteMode)
        {
            OrderedDictionary a = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
            a["PurgeAt"] = stamp;
            a["RowId"] = CsvUtil.Get(sheetRow, KycSheetAdapter.RowIdColumn, "");
            a["NationalId"] = KycSheetAdapter.ExportNationalId(sheetRow);
            a["Name"] = CsvUtil.Get(sheetRow, "Name", "");
            a["NIN"] = CsvUtil.Get(sheetRow, "NIN", "الكود الموحد");
            a["CODE12"] = CsvUtil.Get(sheetRow, "CODE12", "كود 12");
            a["PulledAt"] = CsvUtil.Get(sheetRow, "LastUpdated", "آخر تحديث");
            a["RemoteDocs"] = remoteMode ? DocsPending : DocsNone;
            a["LocalDocs"] = DocsPending;
            return a;
        }

        private static void AppendAudit(string path, List<OrderedDictionary> removed, string stamp, bool remoteMode)
        {
            if (removed.Count == 0) { return; }
            List<OrderedDictionary> audit = LoadAudit(path);
            for (int i = 0; i < removed.Count; i++) { audit.Add(AuditRow(removed[i], stamp, remoteMode)); }
            SaveAudit(path, audit);
        }

        // Every row of one purge run carries the same PurgeAt.
        private static void RemoveAuditRows(string path, string stamp)
        {
            List<OrderedDictionary> audit = LoadAudit(path);
            List<OrderedDictionary> kept = new List<OrderedDictionary>();
            for (int i = 0; i < audit.Count; i++)
            {
                if (CsvUtil.Get(audit[i], "PurgeAt", "") != stamp) { kept.Add(audit[i]); }
            }
            if (kept.Count != audit.Count) { SaveAudit(path, kept); }
        }

        // Set «column» to «value» on every audit row whose NationalId is in «nids».
        private static void UpdateAudit(string path, string column, List<string> nids, string value)
        {
            if (nids.Count == 0) { return; }
            List<OrderedDictionary> audit = LoadAudit(path);
            if (audit.Count == 0) { return; }
            HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string nid in nids) { set.Add(nid); }
            bool changed = false;
            for (int i = 0; i < audit.Count; i++)
            {
                if (!set.Contains(KycSheetAdapter.DigitsOnly(CsvUtil.Get(audit[i], "NationalId", "")))) { continue; }
                if (CsvUtil.Get(audit[i], column, "") == value) { continue; }
                if (audit[i].Contains(column)) { audit[i][column] = value; } else { audit[i].Add(column, value); }
                changed = true;
            }
            if (changed) { SaveAudit(path, audit); }
        }

        // Post-condition for the local side: an audit row is «ok» exactly when no folder
        // for its NID is left under the docs root, «failed» while one is, «none» when
        // there is no docs root. Covers earlier runs' failures once an orphan sweep got them.
        private static void SettleLocalAudit(string path, string docsRoot)
        {
            List<OrderedDictionary> audit = LoadAudit(path);
            if (audit.Count == 0) { return; }
            bool changed = false;
            for (int i = 0; i < audit.Count; i++)
            {
                string st = CsvUtil.Get(audit[i], "LocalDocs", "");
                if (st == DocsOk || st == DocsNone) { continue; }
                string value;
                if (string.IsNullOrEmpty(docsRoot))
                {
                    value = DocsNone;
                }
                else
                {
                    string nid = KycSheetAdapter.DigitsOnly(CsvUtil.Get(audit[i], "NationalId", ""));
                    bool exists = false;
                    foreach (string c in NidFolderCandidates(docsRoot, nid))
                    {
                        if (Directory.Exists(c)) { exists = true; break; }
                    }
                    value = exists ? DocsFailed : DocsOk;
                }
                if (st == value) { continue; }
                if (audit[i].Contains("LocalDocs")) { audit[i]["LocalDocs"] = value; }
                else { audit[i].Add("LocalDocs", value); }
                changed = true;
            }
            if (changed) { SaveAudit(path, audit); }
        }

        private static void SaveAudit(string path, List<OrderedDictionary> rows)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) { Directory.CreateDirectory(dir); }
            SheetSync.PersistCsv(path, AuditColumns, rows);
        }

        // «from» minus the NIDs in «a» and «b».
        private static List<string> Minus(List<string> from, List<string> a, List<string> b)
        {
            HashSet<string> skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string nid in a) { skip.Add(nid); }
            foreach (string nid in b) { skip.Add(nid); }
            List<string> left = new List<string>();
            foreach (string nid in from)
            {
                if (!skip.Contains(nid)) { left.Add(nid); }
            }
            return left;
        }

        // Keep only the newest purge backups beside the sheet.
        private static void PruneBackups(string sheet, Action<string, string> log)
        {
            try
            {
                string dir = Path.GetDirectoryName(sheet);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { return; }
                string[] backups = Directory.GetFiles(dir, Path.GetFileName(sheet) + ".bak-purge-*");
                if (backups.Length <= KeepBackups) { return; }
                Array.Sort(backups, StringComparer.Ordinal);
                for (int i = 0; i < backups.Length - KeepBackups; i++)
                {
                    try { File.Delete(backups[i]); } catch { }
                }
                log("purge: old purge backups pruned (" + (backups.Length - KeepBackups) + ")", "INFO");
            }
            catch { }
        }

        // ---- helpers -----------------------------------------------------------------

        // Same sheet OperatorFlow's تكويد path uses: the one this run prepared, else the
        // configured one, else the inbox copy, else the SftpCache sheet of the last run.
        internal static string ResolveWorkingSheet(BotConfig cfg)
        {
            if (cfg == null) { return ""; }
            return FirstExistingFile(
                SftpInbox.LastWorkingSheet,
                cfg.SheetPath,
                SftpInbox.LastInboxSheet,
                !string.IsNullOrEmpty(cfg.BaseDir)
                    ? Path.Combine(cfg.BaseDir, "SftpCache", SftpInbox.SheetFileName)
                    : "");
        }

        // Where the sync puts the images: Settings «مجلد المستندات», else the root the
        // last sync published to. Never created here.
        internal static string ResolveDocsRoot(BotConfig cfg)
        {
            if (cfg == null) { return ""; }
            string configured = (cfg.ScansRoot ?? "").Trim();
            if (!string.IsNullOrEmpty(configured) && Directory.Exists(configured))
            {
                try { return Path.GetFullPath(configured); } catch { return configured; }
            }
            if (!string.IsNullOrEmpty(SftpInbox.LastDocsRoot) && Directory.Exists(SftpInbox.LastDocsRoot))
            {
                return SftpInbox.LastDocsRoot;
            }
            return "";
        }

        private static string FirstExistingFile(params string[] paths)
        {
            if (paths == null) { return ""; }
            for (int i = 0; i < paths.Length; i++)
            {
                string p = paths[i];
                if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) { return p; }
            }
            return "";
        }

        internal static DateTime? ReadStamp(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) { return null; }
            string t = text.Trim();
            DateTime d;
            if (DateTime.TryParseExact(t, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out d))
            {
                return d;
            }
            if (DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) { return d; }
            return null;
        }

        private static void LogKept(Action<string, string> log, ref int logged, string prefix, OrderedDictionary row, string why)
        {
            if (logged >= MaxLoggedKeys) { return; }
            logged++;
            log("purge: " + prefix + "RowId=" + CsvUtil.Get(row, KycSheetAdapter.RowIdColumn, "") +
                " NID=" + KycSheetAdapter.ExportNationalId(row) +
                (why.Length > 0 ? " — " + why : "") +
                (logged == MaxLoggedKeys ? " (further ones not logged)" : ""), "INFO");
        }

        private static bool IsStopped(Func<bool> isCancelled)
        {
            try { return isCancelled != null && isCancelled(); }
            catch { return false; }
        }

        // ---- what the operator sees ------------------------------------------------

        public static string DescribePlan(PurgePlan p)
        {
            if (p == null) { return ""; }
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("تنظيف «customer_kyc.csv» من الصفوف المسحوبة (CODES_PULLED)");
            sb.AppendLine();
            sb.AppendLine("الصفوف الآن: " + p.RowsBefore + "   (بعد جلب " + p.ServerRowsAppended + " صف جديد من الخادم)");
            sb.AppendLine("سيُحذف: " + p.RemovableRows + " صف مسحوب منذ " + p.MinAgeDays + " يوم أو أكثر");
            sb.AppendLine("يبقى: " + p.KeptRows + " صف" + KeptDetail(p));
            sb.AppendLine("مجلدات المستندات المحلية: " + p.LocalFolders.Count +
                "   (+ " + p.OrphanFolders.Count + " مجلد يتيم بلا صف)");
            if (p.RemoteMode)
            {
                sb.AppendLine("مجلدات الخادم البعيدة: " + p.RemoteNids +
                    (p.RetryRemoteNids > 0 ? "   (منها " + p.RetryRemoteNids + " متبقية من تنظيف سابق)" : "") +
                    " — قد يستغرق دقائق لكل مئة عميل");
            }
            sb.AppendLine();
            sb.AppendLine("تُحفظ نسخة احتياطية من الشيت قبل الحذف، ويُعاد الشيت كما كان إن لم يصل إلى الخادم.");
            sb.Append("متابعة؟");
            return sb.ToString();
        }

        private static string KeptDetail(PurgePlan p)
        {
            string s = "";
            if (p.UndeliveredRows > 0) { s += "  غير مُسلّم للخادم: " + p.UndeliveredRows; }
            if (p.TooRecentRows > 0) { s += "  مسحوب حديثاً: " + p.TooRecentRows; }
            if (p.UnknownAgeRows + p.UnkeyedRows > 0) { s += "  بلا تاريخ/رقم: " + (p.UnknownAgeRows + p.UnkeyedRows); }
            return s.Length > 0 ? " (" + s.Trim() + ")" : "";
        }

        public static string DescribeResult(PurgeResult r)
        {
            if (r == null) { return ""; }
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(r.RolledBack ? "لم يتم الحذف — أُعيد الشيت كما كان." : (r.Ok ? "تم." : "توقف التنظيف."));
            if (r.Note.Length > 0) { sb.AppendLine(r.Note); }
            sb.AppendLine();
            sb.AppendLine("الشيت: " + r.RowsBefore + " → " + r.RowsAfter + " صف");
            if (r.BackupPath.Length > 0) { sb.AppendLine("النسخة الاحتياطية: " + r.BackupPath); }
            if (r.AuditPath.Length > 0) { sb.AppendLine("سجل الحذف: " + r.AuditPath); }
            if (r.RemoteAttempted && r.RemoteNids > 0)
            {
                sb.AppendLine("مجلدات الخادم: " + r.RemoteNidsOk + " حُذفت، " + r.RemoteNidsRemaining +
                    " متبقية، " + r.RemoteNidsPending + " لم تُفحص (تُعاد في التنظيف القادم)");
            }
            return sb.ToString();
        }
    }
}
