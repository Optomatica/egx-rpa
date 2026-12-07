// =============================================================================
//  SheetMerge.cs - append-only merge of the server's customer_kyc.csv into the
//  working sheet.
//
//  The KYC export keeps appending rows while a session runs. A push that does not
//  first fold those rows into the working sheet replaces them with an older copy.
//  Rules — nothing is ever dropped or re-keyed by a merge:
//    • a server row the working sheet does not have (keyed by the export's RowId,
//      else by national id) is normalised and APPENDED, with the server's own
//      result columns (a sibling RPA machine may already have coded it);
//    • a row both sides have keeps every local value — the RPA owns the result
//      columns, and a server-side edit of an export column is only REPORTED;
//    • a row only the working sheet has stays (a merge never deletes rows);
//    • «skipKeys» — the one exception — names rows the purge (SheetPurge) has just
//      removed locally: the server copy still lists them until the purge's own put
//      lands, so that push's before-push merge must not append them back.
//  Pure logic plus one atomic rewrite of the working sheet, under SheetSync.SheetLock.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Text;

namespace RbaCore
{
    public class SheetMergeResult
    {
        public bool Ok;
        public string Note = "";
        public string ServerCopy = "";
        // "RowId" when the server sheet carries the export's RowId column, else "NationalId".
        public string KeyMode = "";
        public int ServerRows;
        // Working-sheet rows before the merge.
        public int LocalRows;
        // Server rows the working sheet lacked (now appended).
        public int Appended;
        // Working-sheet rows the server also has.
        public int Existing;
        // Existing rows whose export columns / RowId differ on the server (local kept).
        public int ChangedOnServer;
        // Working-sheet rows the server lacks (kept).
        public int LocalOnly;
        // Server rows with neither RowId nor national id — cannot be keyed, skipped.
        public int Unkeyed;
        // Server rows named by the caller's skip set (rows the purge removed locally
        // and is about to remove from the server) — not appended back.
        public int Skipped;
        // First few appended keys, for the log.
        public List<string> AppendedKeys = new List<string>();

        public string Summary()
        {
            return "serverRows=" + ServerRows + " localRows=" + LocalRows +
                   " appended=" + Appended + " existing=" + Existing +
                   " changedOnServer=" + ChangedOnServer + " localOnly=" + LocalOnly +
                   " unkeyed=" + Unkeyed + " skipped=" + Skipped + " key=" + KeyMode;
        }
    }

    public static class SheetMerge
    {
        private const int MaxLoggedKeys = 5;

        // Export-owned columns compared to REPORT a server-side edit. Never applied:
        // the operator classified on the local values and the result columns ride on
        // the same row.
        private static readonly string[] ExportColumns = new string[]
        {
            "Name", "DateOfBirth", "Address", "Mobile", "Email", "Job", "Landline",
            "BrokerCode", "IdIssueDate", "IdExpiryDate", "NationalityCode", "GenderCode",
            "LegalFormCode", "SubFormCode", "IdTypeCode", "GovernorateCode", "CountryCode"
        };

        // True when the sheet's header carries the export's own row key.
        public static bool HeaderHasRowId(string csvPath)
        {
            try
            {
                string[] heads = SheetSync.ReadHeader(csvPath);
                for (int i = 0; i < heads.Length; i++)
                {
                    if (IsRowIdName(heads[i])) { return true; }
                }
            }
            catch { }
            return false;
        }

        // A server copy with no data rows is not a usable reference: it may be a
        // half-written export or the wrong inbox folder. The caller must refuse to
        // push over it rather than treat it as "nothing new".
        public static bool HasDataRows(string csvPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(csvPath) || !File.Exists(csvPath)) { return false; }
                return SheetSync.ImportClientSheet(csvPath).Rows.Count > 0;
            }
            catch { return false; }
        }

        public static SheetMergeResult Merge(
            string workingSheet,
            string serverCopy,
            string scansRoot,
            string defaultBroker,
            Action<string, string> log)
        {
            return Merge(workingSheet, serverCopy, scansRoot, defaultBroker, log, null);
        }

        // «skipKeys»: "R:<RowId>" / "N:<nid>" of rows the purge removed locally. A server
        // row the working sheet lacks AND that is named there is not appended back — it
        // is on its way off the server in the same push. Rows the working sheet still
        // has are matched as usual (the skip never hides an existing row).
        public static SheetMergeResult Merge(
            string workingSheet,
            string serverCopy,
            string scansRoot,
            string defaultBroker,
            Action<string, string> log,
            HashSet<string> skipKeys)
        {
            if (log == null) { log = delegate(string m, string l) { }; }
            SheetMergeResult r = new SheetMergeResult();
            r.ServerCopy = serverCopy ?? "";
            if (string.IsNullOrWhiteSpace(workingSheet) || !File.Exists(workingSheet))
            {
                r.Note = "working sheet missing: " + workingSheet;
                return r;
            }
            if (string.IsNullOrWhiteSpace(serverCopy) || !File.Exists(serverCopy))
            {
                r.Note = "server copy missing: " + serverCopy;
                return r;
            }

            lock (SheetSync.SheetLock)
            {
                try
                {
                    return MergeLocked(workingSheet, serverCopy, scansRoot, defaultBroker, log, skipKeys, r);
                }
                catch (Exception ex)
                {
                    r.Ok = false;
                    r.Note = "merge failed: " + ex.Message;
                    return r;
                }
            }
        }

        private static SheetMergeResult MergeLocked(
            string workingSheet,
            string serverCopy,
            string scansRoot,
            string defaultBroker,
            Action<string, string> log,
            HashSet<string> skipKeys,
            SheetMergeResult r)
        {
            List<OrderedDictionary> server = SheetSync.ImportClientSheet(serverCopy).Rows;
            r.ServerRows = server.Count;
            if (server.Count == 0)
            {
                r.Note = "server copy «" + Path.GetFileName(serverCopy) + "» has no data rows — not a usable reference";
                return r;
            }

            bool serverHasRowId = HeaderHasRowId(serverCopy);
            r.KeyMode = serverHasRowId ? KycSheetAdapter.RowIdColumn : "NationalId";

            string[] header = SheetSync.ReadHeader(workingSheet);
            List<string> columns = new List<string>();
            // Appended rows carry a RowId: make sure the column exists so it is written.
            // The sheet keeps its own header otherwise.
            columns.Add(KycSheetAdapter.RowIdColumn);
            for (int i = 0; i < header.Length; i++)
            {
                if (!string.Equals(header[i], KycSheetAdapter.RowIdColumn, StringComparison.OrdinalIgnoreCase))
                {
                    columns.Add(header[i]);
                }
            }

            List<OrderedDictionary> local = CsvUtil.ReadCsv(workingSheet);
            r.LocalRows = local.Count;

            // Local keys in both forms, so a server row keyed either way still matches.
            // First occurrence wins: a repeated national id is one client.
            Dictionary<string, int> localIndex =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> usedRowIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < local.Count; i++)
            {
                string rid = CsvUtil.Get(local[i], KycSheetAdapter.RowIdColumn, "").Trim();
                if (rid.Length > 0)
                {
                    usedRowIds.Add(rid);
                    Register(localIndex, "R:" + rid, i);
                }
                string nid = KycSheetAdapter.ExportNationalId(local[i]);
                if (nid.Length >= 10) { Register(localIndex, "N:" + nid, i); }
            }

            List<OrderedDictionary> appended = new List<OrderedDictionary>();
            List<int> matched = new List<int>();
            int changed = 0;
            int unkeyed = 0;
            int skipped = 0;
            for (int s = 0; s < server.Count; s++)
            {
                OrderedDictionary raw = server[s];
                int at;
                if (FindLocal(localIndex, raw, serverHasRowId, out at))
                {
                    if (matched.IndexOf(at) < 0) { matched.Add(at); }
                    if (Differs(raw, local[at], at + 1, scansRoot, defaultBroker, serverHasRowId))
                    {
                        changed++;
                        if (changed <= MaxLoggedKeys)
                        {
                            log("sheet merge: row changed on server (local kept) — " +
                                Describe(local[at]), "INFO");
                        }
                    }
                    continue;
                }
                if (skipKeys != null && skipKeys.Count > 0 && IsSkipped(raw, skipKeys))
                {
                    skipped++;
                    continue;
                }
                if (!Keyable(raw, serverHasRowId))
                {
                    unkeyed++;
                    if (unkeyed <= MaxLoggedKeys)
                    {
                        log("sheet merge: server row without RowId or national id skipped — " +
                            Describe(raw), "WARN");
                    }
                    continue;
                }
                OrderedDictionary row;
                KycSheetAdapter.ToWorkingRow(
                    raw, local.Count + appended.Count + 1, scansRoot, defaultBroker, usedRowIds, out row);
                appended.Add(row);
                if (r.AppendedKeys.Count < MaxLoggedKeys) { r.AppendedKeys.Add(Describe(row)); }
            }

            r.Appended = appended.Count;
            r.Existing = matched.Count;
            r.ChangedOnServer = changed;
            r.Unkeyed = unkeyed;
            r.Skipped = skipped;
            r.LocalOnly = local.Count - matched.Count;
            if (skipped > 0)
            {
                log("sheet merge: " + skipped + " server row(s) not appended back — removed by the purge", "INFO");
            }

            if (appended.Count > 0)
            {
                // Keep the sheet's own row order; server rows join at the end.
                local.AddRange(appended);
                SheetSync.PersistCsv(workingSheet, columns.ToArray(), local);
                // PersistCsv swaps a complete file in; prove the rows landed.
                int written = CsvUtil.ReadCsv(workingSheet).Count;
                if (written != local.Count)
                {
                    r.Note = "appended rows not written — rows on disk=" + written +
                        " expected=" + local.Count;
                    return r;
                }
            }
            r.Ok = true;
            r.Note = r.Summary();
            return r;
        }

        private static bool IsRowIdName(string name)
        {
            string h = (name ?? "").Trim();
            return string.Equals(h, KycSheetAdapter.RowIdColumn, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(h, "Row ID", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(h, "rowid", StringComparison.OrdinalIgnoreCase);
        }

        // A server row is skipped when its RowId or its national id is named in the set.
        internal static bool IsSkipped(OrderedDictionary raw, HashSet<string> skipKeys)
        {
            if (raw == null || skipKeys == null) { return false; }
            string rid = KycSheetAdapter.ExportRowId(raw).Trim();
            if (rid.Length > 0 && skipKeys.Contains("R:" + rid)) { return true; }
            string nid = KycSheetAdapter.ExportNationalId(raw);
            if (nid.Length >= 10 && skipKeys.Contains("N:" + nid)) { return true; }
            return false;
        }

        internal static void Register(Dictionary<string, int> index, string key, int at)
        {
            if (!index.ContainsKey(key)) { index[key] = at; }
        }

        // A server row can be keyed by the export's RowId (when the sheet carries that
        // column) or by its national id.
        private static bool Keyable(OrderedDictionary raw, bool serverHasRowId)
        {
            if (serverHasRowId && KycSheetAdapter.ExportRowId(raw).Trim().Length > 0) { return true; }
            return KycSheetAdapter.ExportNationalId(raw).Length >= 10;
        }

        // Locate the working row for a server row: RowId first, then national id — so a
        // client the export re-keyed is still recognised and never appended twice.
        internal static bool FindLocal(
            Dictionary<string, int> localIndex, OrderedDictionary raw, bool serverHasRowId, out int at)
        {
            at = -1;
            if (serverHasRowId)
            {
                string rid = KycSheetAdapter.ExportRowId(raw).Trim();
                if (rid.Length > 0 && localIndex.TryGetValue("R:" + rid, out at)) { return true; }
            }
            string nid = KycSheetAdapter.ExportNationalId(raw);
            if (nid.Length >= 10 && localIndex.TryGetValue("N:" + nid, out at)) { return true; }
            at = -1;
            return false;
        }

        // Server-side edit of an export column on a row both sides have. Both rows go
        // through the same normalisation so derived values (fake address, default dates)
        // compare equal; «position» is the local row's 1-based index, which is what the
        // session-start normalise used to derive them.
        private static bool Differs(
            OrderedDictionary serverRaw,
            OrderedDictionary local,
            int position,
            string scansRoot,
            string defaultBroker,
            bool serverHasRowId)
        {
            if (KycSheetAdapter.ExportNationalId(serverRaw).Length < 10)
            {
                // Rows kept as-is are compared on their raw cells.
                foreach (object k in serverRaw.Keys)
                {
                    string key = k as string;
                    if (string.IsNullOrEmpty(key) || IsRowIdName(key)) { continue; }
                    string a = serverRaw[key] != null ? serverRaw[key].ToString().Trim() : "";
                    string b = local.Contains(key) && local[key] != null ? local[key].ToString().Trim() : null;
                    if (b == null || !string.Equals(a, b, StringComparison.Ordinal)) { return true; }
                }
                return false;
            }
            OrderedDictionary n = KycSheetAdapter.NormalizeRow(serverRaw, position, scansRoot, defaultBroker);
            for (int i = 0; i < ExportColumns.Length; i++)
            {
                string a = CsvUtil.Get(n, ExportColumns[i], "").Trim();
                string b = CsvUtil.Get(local, ExportColumns[i], "").Trim();
                if (!string.Equals(a, b, StringComparison.Ordinal)) { return true; }
            }
            if (serverHasRowId)
            {
                string a = KycSheetAdapter.ExportRowId(serverRaw).Trim();
                string b = CsvUtil.Get(local, KycSheetAdapter.RowIdColumn, "").Trim();
                if (a.Length > 0 && !string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) { return true; }
            }
            return false;
        }

        private static string Describe(OrderedDictionary row)
        {
            return "RowId=" + CsvUtil.Get(row, KycSheetAdapter.RowIdColumn, "") +
                   " NID=" + KycSheetAdapter.ExportNationalId(row) +
                   " «" + CsvUtil.Get(row, "Name", "") + "»";
        }
    }
}
