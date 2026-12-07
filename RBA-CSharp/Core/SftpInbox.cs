// =============================================================================
//  SftpInbox.cs - pull KYC sheet + docs from local SFTP root (or sftp.exe).
//  Default lab mode mirrors C:\RPA-SFTP\inbox → workspace (real-folder SFTP sim).
// =============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace RbaCore
{
    public class SftpSyncResult
    {
        public bool Ok;
        public string Mode;
        public string SheetPath;
        public string DocsRoot;
        public int DocsFolders;
        public string Note;
    }

    // Result of a lightweight connection probe (list remote/local inbox files).
    public class SftpProbeResult
    {
        public bool Ok;
        public string Mode;
        public string Note;
        public int FileCount;
        public List<string> Entries = new List<string>();
    }

    // Outcome of SftpInbox.PushSheetToInbox. «Delivered» is what a caller that changed
    // the ROW SET (SheetPurge) needs to know: the server copy — the remote file, or the
    // inbox/mirror sheet that stands in for it — now holds the working sheet.
    public class SheetPushResult
    {
        // The config talks to a remote SFTP host.
        public bool Remote;
        // Remote put succeeded, or (without a remote) the local inbox/mirror copy was written.
        public bool Delivered;
        public string Note = "";
    }

    // Outcome of SftpInbox.DeleteRemoteDocTrees. Every requested NID ends in exactly one
    // of NidsOk / NidsRemaining / NidsPending.
    public class RemoteDocsDeleteResult
    {
        // All passes ran over every requested NID (not aborted, not stopped).
        public bool Ok;
        // Nothing to delete on a remote: offline / local-mirror mode has no remote docs.
        public bool NotRemote;
        public string Note = "";
        public int NidsRequested;
        // Remote {NID} folders the inventory found document images in.
        public int NidsWithFiles;
        public int FilesDeleted;
        // `rm` / `rmdir` errors seen in the sftp output (a success prints nothing).
        public int DeleteErrors;
        // Verified by a second inventory: no listed image left.
        public int NidsOk;
        public List<string> Remaining = new List<string>();
        // Not reached (stopped / aborted) or not verifiable — retry next time.
        public List<string> Pending = new List<string>();
    }

    public static class SftpInbox
    {
        public const string DefaultLocalRoot = @"C:\RPA-SFTP";
        public const string InboxRelative = "inbox";
        public const string SheetFileName = "customer_kyc.csv";
        public const string DocsRelative = "docs";
        // Inbox sheet actually used on the last offline/SFTP sync (push writes here).
        public static string LastInboxSheet = "";
        public static string LastDocsRoot = "";
        public static string LastWorkingSheet = "";
        // Mode of the last Sync: "sftp-cli", "local-mirror", "offline" or "cache-fallback".
        // cache-fallback means the sheet is yesterday's copy, so pushing it back overwrites
        // whatever the export added since.
        public static string LastSyncMode = "";

        public static string ResolveLocalRoot(BotConfig cfg)
        {
            if (cfg != null && !string.IsNullOrWhiteSpace(cfg.SftpLocalRoot))
            {
                return cfg.SftpLocalRoot.Trim();
            }
            if (cfg != null && cfg.SftpOfflineMode && !string.IsNullOrWhiteSpace(cfg.BaseDir))
            {
                string bundled = Path.Combine(cfg.BaseDir, "OfflineInbox");
                if (Directory.Exists(bundled)) { return bundled; }
            }
            return DefaultLocalRoot;
        }

        // After a live SFTP pull, images live in SftpCache (kyc-imports/{NID}), not OfflineInbox\docs.
        private static string PreferRemoteCacheDocs(string cacheDocs, BotConfig cfg, string inboxDocs)
        {
            string[] roots = EffectiveDocsRoots(cacheDocs);
            for (int i = 0; i < roots.Length; i++)
            {
                if (IsUsableDocsRoot(roots[i])) { return roots[i]; }
            }
            return PreferConfiguredDocs(cfg, cacheDocs, inboxDocs);
        }

        private static string PreferConfiguredDocs(BotConfig cfg, string cacheDocs, string inboxDocs)
        {
            string configured = cfg != null ? (cfg.ScansRoot ?? "").Trim() : "";
            if (IsUsableDocsRoot(configured) &&
                !PathsEqual(configured, cacheDocs) &&
                configured.IndexOf("SftpCache", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return configured;
            }
            if (IsUsableDocsRoot(inboxDocs)) { return inboxDocs; }
            return cacheDocs;
        }

        private static bool IsUsableDocsRoot(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) { return false; }
            try
            {
                string[] dirs = Directory.GetDirectories(path);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string[] files = Directory.GetFiles(dirs[i]);
                    if (files != null && files.Length > 0) { return true; }
                }
                string[] top = Directory.GetFiles(path);
                return top != null && top.Length > 0;
            }
            catch { return false; }
        }

        private static bool PathsEqual(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) { return false; }
            try
            {
                return string.Equals(
                    Path.GetFullPath(a).TrimEnd('\\', '/'),
                    Path.GetFullPath(b).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase); }
        }

        private static bool HasOfflineSheet(string localRoot)
        {
            try { return File.Exists(RemoteSheetPath(localRoot)); }
            catch { return false; }
        }

        public static string InboxPath(string localRoot)
        {
            string root = localRoot ?? DefaultLocalRoot;
            if (LooksLikeInboxFolder(root)) { return root; }
            return Path.Combine(root, InboxRelative);
        }

        // Accept either C:\data\inbox or C:\data (parent that contains inbox\).
        private static bool LooksLikeInboxFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) { return false; }
            if (File.Exists(Path.Combine(path, SheetFileName))) { return true; }
            if (Directory.Exists(Path.Combine(path, DocsRelative))) { return true; }
            string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.Equals(name, InboxRelative, StringComparison.OrdinalIgnoreCase);
        }

        public static string RemoteSheetPath(string localRoot)
        {
            return Path.Combine(InboxPath(localRoot), SheetFileName);
        }

        public static string RemoteDocsPath(string localRoot)
        {
            return Path.Combine(InboxPath(localRoot), DocsRelative);
        }

        // Remote inbox folder name. Empty / "." = server home (no extra cd).
        public static string ResolveRemoteInbox(BotConfig cfg)
        {
            if (cfg == null || string.IsNullOrWhiteSpace(cfg.SftpRemoteInbox))
            {
                return InboxRelative;
            }
            string v = cfg.SftpRemoteInbox.Trim().Replace("\\", "/").Trim('/');
            if (string.IsNullOrEmpty(v) || v == ".") { return ""; }
            if (string.Equals(v, InboxRelative, StringComparison.OrdinalIgnoreCase))
            {
                return "kyc-imports";
            }
            return v;
        }

        public static bool UsesOfflineFiles(BotConfig cfg)
        {
            if (cfg == null) { return true; }
            if (cfg.SftpOfflineMode) { return true; }
            return !UsesRemoteCli(cfg);
        }

        // Probe SFTP (or local inbox) and log a short file listing — no full download.
        public static SftpProbeResult TestConnection(BotConfig cfg, Action<string, string> log)
        {
            if (log == null) { log = delegate(string m, string l) { }; }
            SftpProbeResult result = new SftpProbeResult();
            if (cfg == null)
            {
                result.Note = "missing config";
                log(result.Note, "ERROR");
                return result;
            }

            if (!HasRemoteHost(cfg))
            {
                result.Mode = cfg != null && cfg.SftpOfflineMode ? "offline" : "local-mirror";
                string localRoot = ResolveLocalRoot(cfg);
                string inbox = InboxPath(localRoot);
                string sheet = RemoteSheetPath(localRoot);
                string docs = RemoteDocsPath(localRoot);
                log("source probe mode=" + result.Mode + " root=" + inbox, "INFO");
                if (!Directory.Exists(inbox))
                {
                    result.Note = "local inbox missing: " + inbox;
                    log(result.Note, "ERROR");
                    return result;
                }
                try
                {
                    if (File.Exists(sheet))
                    {
                        FileInfo fi = new FileInfo(sheet);
                        string line = SheetFileName + "  (" + fi.Length + " bytes)";
                        result.Entries.Add(line);
                        log("  file: " + line, "OK");
                    }
                    else
                    {
                        log("  missing: " + SheetFileName, "WARN");
                    }
                    if (Directory.Exists(docs))
                    {
                        string[] dirs = Directory.GetDirectories(docs);
                        result.Entries.Add("docs/ (" + dirs.Length + " folders)");
                        log("  docs folders: " + dirs.Length, "OK");
                        int shown = 0;
                        for (int i = 0; i < dirs.Length && shown < 40; i++)
                        {
                            string name = Path.GetFileName(dirs[i]);
                            int files = 0;
                            try { files = Directory.GetFiles(dirs[i], "*", SearchOption.AllDirectories).Length; }
                            catch { }
                            string line = "docs/" + name + "  (" + files + " files)";
                            result.Entries.Add(line);
                            log("  " + line, "INFO");
                            shown++;
                        }
                        if (dirs.Length > shown)
                        {
                            log("  … +" + (dirs.Length - shown) + " more doc folders", "INFO");
                        }
                    }
                    else
                    {
                        log("  docs folder missing under inbox", "WARN");
                    }
                }
                catch (Exception ex)
                {
                    result.Note = ex.Message;
                    log("SFTP local probe failed: " + ex.Message, "ERROR");
                    return result;
                }
                result.FileCount = result.Entries.Count;
                result.Ok = true;
                result.Note = result.Mode + " inbox reachable — " + result.FileCount +
                    " entries at " + inbox;
                log(result.Note, "OK");
                return result;
            }

            result.Mode = "sftp-cli";
            string listing;
            string note;
            if (!TrySftpCliList(cfg, log, out listing, out note))
            {
                result.Note = note;
                log("SFTP connection FAILED — " + note, "ERROR");
                return result;
            }

            string[] rawLines = (listing ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            int listed = 0;
            for (int i = 0; i < rawLines.Length; i++)
            {
                string line = (rawLines[i] ?? "").Trim();
                if (string.IsNullOrEmpty(line)) { continue; }
                // Skip OpenSSH noise / prompts.
                if (line.StartsWith("sftp>", StringComparison.OrdinalIgnoreCase)) { continue; }
                if (line.IndexOf("Connected to", StringComparison.OrdinalIgnoreCase) >= 0) { continue; }
                if (line.IndexOf("Changing to:", StringComparison.OrdinalIgnoreCase) >= 0) { continue; }
                if (line.IndexOf("Connection closed", StringComparison.OrdinalIgnoreCase) >= 0) { continue; }
                result.Entries.Add(line);
                if (listed < 80)
                {
                    log("  remote: " + line, "INFO");
                }
                listed++;
            }
            if (listed > 80)
            {
                log("  … +" + (listed - 80) + " more remote lines", "INFO");
            }
            result.FileCount = listed;
            result.Ok = true;
            result.Note = "connected " + (cfg.SftpUser ?? "") + "@" + cfg.SftpHost +
                          ":" + (cfg.SftpPort > 0 ? cfg.SftpPort : BotConfig.DefaultSftpPort) +
                          " — listed " + listed + " lines";
            log("SFTP connection OK — " + result.Note, "OK");
            return result;
        }

        // Sync remote inbox into workspace cache. LocalMirror always works without sshd.
        public static SftpSyncResult Sync(BotConfig cfg, Action<string, string> log)
        {
            if (log == null) { log = delegate(string m, string l) { }; }
            SftpSyncResult result = new SftpSyncResult();
            string localRoot = ResolveLocalRoot(cfg);
            string cacheRoot = Path.Combine(cfg.BaseDir, "SftpCache");
            string cacheSheet = Path.Combine(cacheRoot, SheetFileName);
            string destDocs = ResolveOperatorDocsRoot(cfg);
            string cacheDocs = destDocs;

            try
            {
                Directory.CreateDirectory(cacheRoot);
                Directory.CreateDirectory(destDocs);
            }
            catch (Exception ex)
            {
                result.Note = "cannot create SFTP cache: " + ex.Message;
                log(result.Note, "ERROR");
                return result;
            }

            bool offline = UsesOfflineFiles(cfg);
            if (offline)
            {
                return SyncOffline(cfg, cacheRoot, cacheSheet, cacheDocs, log, result);
            }

            bool useCli = UsesRemoteCli(cfg);

            if (useCli)
            {
                result.Mode = "sftp-cli";
                string note;
                log("SFTP docs destination (settings) = " + destDocs, "INFO");
                if (!TrySftpCliDownload(cfg, cacheSheet, destDocs, log, out note))
                {
                    result.Note = note;
                    log("SFTP CLI failed — " + note, "WARN");
                    if (File.Exists(cacheSheet))
                    {
                        log("Using last SftpCache after remote failure", "WARN");
                        result.Mode = "cache-fallback";
                    }
                    else
                    {
                        log("No cache — falling back to local inbox files", "WARN");
                        useCli = false;
                    }
                }
                else
                {
                    result.Note = note;
                }
            }

            if (!useCli || result.Mode == "cache-fallback")
            {
                if (result.Mode != "cache-fallback")
                {
                    result.Mode = offline && cfg.SftpOfflineMode ? "offline" : "local-mirror";
                    string remoteSheet = RemoteSheetPath(localRoot);
                    string remoteDocs = RemoteDocsPath(localRoot);
                    if (!File.Exists(remoteSheet) && File.Exists(cacheSheet))
                    {
                        log("Local inbox sheet missing — using existing SftpCache", "WARN");
                        result.Mode = "cache-fallback";
                    }
                    else if (!File.Exists(remoteSheet))
                    {
                        result.Note = "offline sheet missing: " + remoteSheet +
                                      " — ضع customer_kyc.csv داخل المجلد المحلي/inbox أو فعّل SFTP";
                        log(result.Note, "ERROR");
                        return result;
                    }
                    else
                    {
                        File.Copy(remoteSheet, cacheSheet, true);
                        log(result.Mode + " sheet ← " + remoteSheet, "OK");
                        if (Directory.Exists(remoteDocs))
                        {
                            MirrorDirectory(remoteDocs, cacheDocs);
                            log(result.Mode + " docs ← " + remoteDocs, "OK");
                        }
                        result.Note = result.Mode + " from " + InboxPath(localRoot);
                    }
                }
            }

            result.SheetPath = cacheSheet;
            LastSyncMode = result.Mode ?? "";
            string pulledDocs = string.Equals(result.Mode, "sftp-cli", StringComparison.OrdinalIgnoreCase)
                ? PreferRemoteCacheDocs(cacheDocs, cfg, RemoteDocsPath(localRoot))
                : PreferConfiguredDocs(cfg, cacheDocs, RemoteDocsPath(localRoot));
            result.DocsRoot = PublishDocsToConfigured(cfg, pulledDocs, cacheDocs, log);
            DocImageCompose.PrepareTree(result.DocsRoot, cfg, log);
            result.DocsFolders = CountDocFolders(result.DocsRoot);
            result.Ok = File.Exists(cacheSheet);
            if (result.Ok)
            {
                cfg.SheetPath = cacheSheet;
                LastDocsRoot = result.DocsRoot;
                log("SFTP sync ok — sheet=" + cacheSheet + " docs=" + result.DocsRoot +
                    " folders=" + result.DocsFolders + " mode=" + result.Mode, "OK");
            }
            return result;
        }

        // Offline: stay on the operator folder from Settings (no AppData swap, no SFTP password).
        private static SftpSyncResult SyncOffline(
            BotConfig cfg,
            string cacheRoot,
            string cacheSheet,
            string cacheDocs,
            Action<string, string> log,
            SftpSyncResult result)
        {
            result.Mode = "offline";
            string localRoot = ResolveLocalRoot(cfg);
            string inboxSheet = FirstExistingFile(
                RemoteSheetPath(localRoot),
                Path.Combine(localRoot ?? "", SheetFileName),
                cfg != null ? cfg.SheetPath : "");
            if (string.IsNullOrEmpty(inboxSheet))
            {
                result.Note = "offline sheet missing under " + localRoot +
                    " — ضع customer_kyc.csv في المجلد المحلي أو inbox";
                log(result.Note, "ERROR");
                return result;
            }

            string inboxDocs = FirstExistingDir(
                RemoteDocsPath(localRoot),
                Path.Combine(localRoot ?? "", "inbox", DocsRelative),
                Path.Combine(localRoot ?? "", DocsRelative),
                cfg != null ? cfg.ScansRoot : "");

            try
            {
                File.Copy(inboxSheet, cacheSheet, true);
            }
            catch (Exception ex)
            {
                result.Note = "cannot copy offline sheet: " + ex.Message;
                log(result.Note, "ERROR");
                return result;
            }

            if (!string.IsNullOrEmpty(inboxDocs))
            {
                try { MirrorDirectory(inboxDocs, cacheDocs); }
                catch (Exception ex) { log("offline docs copy: " + ex.Message, "WARN"); }
            }

            LastInboxSheet = inboxSheet;
            result.SheetPath = cacheSheet;
            LastSyncMode = result.Mode ?? "";
            string pulled = !string.IsNullOrEmpty(inboxDocs) ? inboxDocs : cacheDocs;
            result.DocsRoot = PublishDocsToConfigured(cfg, pulled, cacheDocs, log);
            DocImageCompose.PrepareTree(result.DocsRoot, cfg, log);
            result.DocsFolders = CountDocFolders(result.DocsRoot);
            result.Ok = File.Exists(cacheSheet);
            result.Note = "offline from " + inboxSheet + " docs=" + result.DocsRoot;
            if (result.Ok)
            {
                LastDocsRoot = result.DocsRoot;
                cfg.SheetPath = cacheSheet;
                log(result.Note + " folders=" + result.DocsFolders, "OK");
            }
            return result;
        }

        private static void CopySheetTo(string workingSheet, string dest, Action<string, string> log, int rows)
        {
            if (string.IsNullOrWhiteSpace(dest)) { return; }
            string dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir)) { Directory.CreateDirectory(dir); }
            File.Copy(workingSheet, dest, true);
            log("sheet push → " + dest + " (" + rows + " clients)", "OK");
        }

        private static int CountDataRows(string path)
        {
            try
            {
                string[] lines = File.ReadAllLines(path);
                int n = 0;
                for (int i = 1; i < lines.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(lines[i])) { n++; }
                }
                return n;
            }
            catch { return 0; }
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

        private static string FirstExistingDir(params string[] paths)
        {
            if (paths == null) { return ""; }
            for (int i = 0; i < paths.Length; i++)
            {
                string p = paths[i];
                if (IsUsableDocsRoot(p) &&
                    (p ?? "").IndexOf("SftpCache", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return p;
                }
            }
            for (int i = 0; i < paths.Length; i++)
            {
                if (IsUsableDocsRoot(paths[i])) { return paths[i]; }
            }
            return "";
        }

        // ---- server-copy refresh (append-only merge) ---------------------------
        // The KYC export keeps appending rows to customer_kyc.csv while a session runs.
        // Every push first folds those rows into the working sheet (SheetMerge), and a
        // timer does the same every SheetRefreshMinutes so the working sheet never falls
        // far behind. Nothing on the server is ever replaced by an older copy: when the
        // server copy cannot be fetched, the remote push is skipped.
        public const int DefaultRefreshMinutes = 15;
        private static readonly object RefreshGate = new object();
        private static System.Threading.Timer _refreshTimer;
        private static DateTime _lastRefreshAt = DateTime.MinValue;

        public static DateTime LastRefreshAt { get { return _lastRefreshAt; } }

        // The file that plays the server's role in offline / local-mirror mode: the
        // inbox sheet the session read from, else the mirror's customer_kyc.csv.
        public static string LocalServerSheet(BotConfig cfg)
        {
            string localRoot = ResolveLocalRoot(cfg);
            return FirstExistingFile(
                LastInboxSheet,
                RemoteSheetPath(localRoot),
                Path.Combine(localRoot ?? "", SheetFileName));
        }

        public static bool HasLocalServerCopy(BotConfig cfg)
        {
            return !string.IsNullOrEmpty(LocalServerSheet(cfg));
        }

        // Start the periodic merge for the current session. Re-starting is safe.
        public static void StartPeriodicRefresh(BotConfig cfg, Action<string, string> log)
        {
            if (log == null) { log = delegate(string m, string l) { }; }
            StopPeriodicRefresh();
            if (cfg == null) { return; }
            int minutes = cfg.Settings != null ? cfg.Settings.SheetRefreshMinutes : DefaultRefreshMinutes;
            if (minutes <= 0)
            {
                log("sheet refresh timer: off (sheetRefreshMinutes=" + minutes +
                    ") — only the before-push merge runs", "WARN");
                return;
            }
            if (!UsesRemoteCli(cfg) && !HasLocalServerCopy(cfg))
            {
                log("sheet refresh timer: off — no server copy to merge from (offline folder only)", "INFO");
                return;
            }
            TimeSpan every = TimeSpan.FromMinutes(minutes);
            string source = UsesRemoteCli(cfg) ? "SFTP" : "local inbox copy";
            _refreshTimer = new System.Threading.Timer(
                delegate(object state)
                {
                    // Never two merges at once. The before-push merge takes the same gate
                    // and waits; a tick that collides with it is simply skipped — the push
                    // merges again anyway.
                    if (!System.Threading.Monitor.TryEnter(RefreshGate)) { return; }
                    try
                    {
                        BotConfig c = state as BotConfig;
                        if (c == null || string.IsNullOrEmpty(LastWorkingSheet)) { return; }
                        RefreshFromServerLocked(c, LastWorkingSheet, log, "periodic");
                    }
                    catch (Exception ex)
                    {
                        TryLog(log, "periodic sheet refresh failed: " + ex.Message, "WARN");
                    }
                    finally
                    {
                        System.Threading.Monitor.Exit(RefreshGate);
                    }
                },
                cfg,
                every,
                every);
            log("sheet refresh timer: every " + minutes + " min the " + source +
                " «" + SheetFileName + "» rows the working sheet lacks are appended to " +
                (LastWorkingSheet ?? ""), "INFO");
        }

        // Logger call that can never throw: the periodic timer runs on a pool thread
        // with no one left to catch, and the UI log throws once the form is gone.
        private static void TryLog(Action<string, string> log, string message, string level)
        {
            try { if (log != null) { log(message, level); } }
            catch { }
        }

        // Stop the timer and wait out a merge that is already running, so nothing
        // touches the working sheet after the session ended.
        public static void StopPeriodicRefresh()
        {
            System.Threading.Timer t = _refreshTimer;
            _refreshTimer = null;
            if (t != null)
            {
                try { t.Dispose(); } catch { }
            }
            lock (RefreshGate) { }
        }

        // Fetch the server's customer_kyc.csv as it is NOW and append the rows the
        // working sheet lacks (SheetMerge). Blocking: a periodic merge in flight is
        // waited for, because the caller is about to push.
        public static SheetMergeResult RefreshFromServer(
            BotConfig cfg, string workingSheet, Action<string, string> log, string reason)
        {
            string ignored;
            return RefreshFromServer(cfg, workingSheet, log, reason, null, false, out ignored);
        }

        // Same, optionally leaving the fetched server copy on disk (in its own temp folder —
        // the CALLER deletes it) so it can be compared row by row afterwards (SheetPurge).
        // Empty «serverCopyPath» = no second copy exists (the working sheet is the inbox
        // sheet) or nothing was fetched; «Ok» tells which. «skipKeys» (SheetMerge) names
        // rows the purge removed locally that must not be appended back.
        internal static SheetMergeResult RefreshFromServer(
            BotConfig cfg, string workingSheet, Action<string, string> log, string reason,
            HashSet<string> skipKeys, bool keepServerCopy, out string serverCopyPath)
        {
            serverCopyPath = "";
            lock (RefreshGate)
            {
                return RefreshFromServerLocked(cfg, workingSheet, log, reason, skipKeys, keepServerCopy, out serverCopyPath);
            }
        }

        private static SheetMergeResult RefreshFromServerLocked(
            BotConfig cfg, string workingSheet, Action<string, string> log, string reason)
        {
            string ignored;
            return RefreshFromServerLocked(cfg, workingSheet, log, reason, null, false, out ignored);
        }

        private static SheetMergeResult RefreshFromServerLocked(
            BotConfig cfg, string workingSheet, Action<string, string> log, string reason,
            HashSet<string> skipKeys, bool keepServerCopy, out string serverCopyPath)
        {
            serverCopyPath = "";
            if (log == null) { log = delegate(string m, string l) { }; }
            SheetMergeResult r = new SheetMergeResult();
            r.Note = "not attempted";
            if (cfg == null || string.IsNullOrWhiteSpace(workingSheet) || !File.Exists(workingSheet))
            {
                r.Note = "working sheet missing";
                return r;
            }
            if (!UsesRemoteCli(cfg) && PathsEqual(LocalServerSheet(cfg), workingSheet))
            {
                // Offline mode with the working sheet standing in for the inbox sheet:
                // there is no second copy to learn anything from.
                r.Ok = true;
                r.Note = "the local inbox copy is the working sheet itself — nothing to merge";
                log("sheet refresh (" + reason + "): " + r.Note, "INFO");
                return r;
            }
            string dir = Path.Combine(Path.GetTempPath(), "rpa-merge-" + Guid.NewGuid().ToString("N"));
            string serverCopy = Path.Combine(dir, SheetFileName);
            try
            {
                Directory.CreateDirectory(dir);
                string note;
                if (!TryFetchServerSheet(cfg, serverCopy, log, out note))
                {
                    r.Note = "server copy not fetched — " + note;
                    log("sheet refresh (" + reason + "): " + r.Note, "WARN");
                    return r;
                }
                if (!SheetMerge.HasDataRows(serverCopy))
                {
                    r.Note = "server copy «" + SheetFileName + "» has no data rows (" + note +
                        ") — half-written export or wrong inbox folder?";
                    log("sheet refresh (" + reason + "): " + r.Note, "WARN");
                    return r;
                }
                serverCopyPath = serverCopy;
                r = SheetMerge.Merge(workingSheet, serverCopy, cfg.ScansRoot, "1095", log, skipKeys);
                if (r.Ok)
                {
                    _lastRefreshAt = DateTime.Now;
                    string level = r.Appended > 0 ? "OK" : "INFO";
                    log("sheet refresh (" + reason + "): " + r.Summary() + " ← " + note, level);
                    if (r.AppendedKeys.Count > 0)
                    {
                        log("sheet refresh: appended " + r.AppendedKeys[0] +
                            (r.AppendedKeys.Count > 1 ? " … +" + (r.Appended - 1) + " more" : "") +
                            " — new rows need classification before they are processed", "OK");
                    }
                    bool odd = r.ChangedOnServer > 0 || r.Unkeyed > 0 || r.LocalOnly > 0;
                    if (odd || r.Skipped > 0)
                    {
                        // Skipped rows are the purge's own doing — expected, not a warning.
                        log("sheet refresh: changedOnServer=" + r.ChangedOnServer +
                            " (local values kept) unkeyed=" + r.Unkeyed +
                            " localOnly=" + r.LocalOnly + " (kept)" +
                            (r.Skipped > 0 ? " skipped=" + r.Skipped + " (rows being purged)" : ""),
                            odd ? "WARN" : "INFO");
                    }
                }
                else
                {
                    log("sheet refresh (" + reason + "): " + r.Note, "WARN");
                }
                return r;
            }
            catch (Exception ex)
            {
                r.Ok = false;
                r.Note = "refresh failed: " + ex.Message;
                log("sheet refresh (" + reason + "): " + r.Note, "WARN");
                return r;
            }
            finally
            {
                // A kept copy belongs to the caller once the merge succeeded.
                bool kept = keepServerCopy && r.Ok && !string.IsNullOrEmpty(serverCopyPath);
                if (!kept)
                {
                    serverCopyPath = "";
                    try { if (Directory.Exists(dir)) { Directory.Delete(dir, true); } } catch { }
                }
            }
        }

        // Bring the server's current customer_kyc.csv to «destFile» (a .csv name).
        // Remote: a plain `get` into a fresh folder, so a landed file is the only
        // proof of success (a failed get leaves nothing behind). Local modes: copy
        // the inbox sheet that stands in for the server.
        private static bool TryFetchServerSheet(
            BotConfig cfg, string destFile, Action<string, string> log, out string note)
        {
            note = "";
            if (!UsesRemoteCli(cfg))
            {
                string source = LocalServerSheet(cfg);
                if (string.IsNullOrEmpty(source))
                {
                    note = "no local inbox copy to merge from";
                    return false;
                }
                try
                {
                    File.Copy(source, destFile, true);
                }
                catch (Exception ex)
                {
                    note = "cannot read " + source + ": " + ex.Message;
                    return false;
                }
                note = "local copy of " + source;
                return true;
            }

            string sftpExe = FindSftpExe();
            if (string.IsNullOrEmpty(sftpExe))
            {
                note = "sftp.exe not found (install OpenSSH Client)";
                return false;
            }

            string remoteInbox = ResolveRemoteInbox(cfg);
            string batch = Path.Combine(Path.GetTempPath(), "rpa-sftp-get-" + Guid.NewGuid().ToString("N") + ".bat");
            string host = cfg.SftpHost.Trim();
            int port = cfg.SftpPort > 0 ? cfg.SftpPort : BotConfig.DefaultSftpPort;
            string user = string.IsNullOrWhiteSpace(cfg.SftpUser)
                ? Environment.UserName
                : cfg.SftpUser.Trim();

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("lcd " + QuoteSftp(Path.GetDirectoryName(destFile)));
            AppendCd(sb, remoteInbox);
            sb.AppendLine("get " + SheetFileName + " " + Path.GetFileName(destFile));
            sb.AppendLine("bye");
            File.WriteAllText(batch, sb.ToString(), Encoding.ASCII);

            try
            {
                string listing;
                int exitCode;
                if (!RunSftpBatch(sftpExe, port, batch, user, host,
                    cfg != null ? cfg.SftpPassword : "", 120000, out listing, out exitCode, out note))
                {
                    return false;
                }
                long size = -1;
                try { size = new FileInfo(destFile).Length; } catch { }
                if (size <= 0)
                {
                    note = "«" + SheetFileName + "» was not downloaded (sftp exit=" + exitCode +
                        ") — check the inbox folder name and the remote file name; " +
                        SanitizeSftpLog(listing, 300);
                    return false;
                }
                note = "sftp " + user + "@" + host + ":" + port + "/" +
                    (string.IsNullOrEmpty(remoteInbox) ? "" : remoteInbox + "/") + SheetFileName +
                    " (" + size + " bytes, exit=" + exitCode + ")";
                log("SFTP server copy fetched for merge → " + note, "OK");
                return true;
            }
            catch (Exception ex)
            {
                note = ex.Message;
                return false;
            }
            finally
            {
                try { File.Delete(batch); } catch { }
            }
        }

        // Write working sheet back to inbox (local mirror and/or remote SFTP when host is set).
        //
        // Order matters: the server's rows are merged in FIRST, so every copy written
        // below — mirror and remote — is a superset of what the server holds. When the
        // server copy cannot be fetched, the remote put is refused: an unverifiable
        // server is not proof that nothing was added.
        public static SheetPushResult PushSheetToInbox(BotConfig cfg, string workingSheet, Action<string, string> log)
        {
            return PushSheetToInbox(cfg, workingSheet, log, null);
        }

        // «skipKeys» (SheetMerge.Merge): rows the purge removed locally — the before-push
        // merge must not append them back from the server copy they are about to leave.
        internal static SheetPushResult PushSheetToInbox(
            BotConfig cfg, string workingSheet, Action<string, string> log, HashSet<string> skipKeys)
        {
            if (log == null) { log = delegate(string m, string l) { }; }
            SheetPushResult result = new SheetPushResult();
            result.Remote = UsesRemoteCli(cfg);
            if (string.IsNullOrWhiteSpace(workingSheet) || !File.Exists(workingSheet))
            {
                result.Note = "working sheet missing";
                return result;
            }
            bool remote = result.Remote;
            bool staleCache = string.Equals(
                LastSyncMode, "cache-fallback", StringComparison.OrdinalIgnoreCase);
            bool localServer = !remote && HasLocalServerCopy(cfg);

            // 1) Fold in whatever the export wrote since the last sync.
            //    Nothing to verify against (offline folder, no inbox copy) → as before.
            bool verified = !(remote || localServer);
            if (remote || localServer)
            {
                string serverCopyPath;
                SheetMergeResult merge = RefreshFromServer(
                    cfg, workingSheet, log, "before-push", skipKeys, false, out serverCopyPath);
                verified = merge != null && merge.Ok;
            }

            try
            {
                // The pushed sheet is what the KYC consumer reads back — it must keep the
                // RowId first column even when this path (classify write-back, XML merge,
                // تكويد-only re-push) never re-ran the normalise step.
                if (KycSheetAdapter.EnsureRowIdColumn(workingSheet))
                {
                    log("sheet RowId column ensured → " + workingSheet, "INFO");
                }
            }
            catch (Exception ex)
            {
                log("sheet RowId ensure failed: " + ex.Message, "WARN");
            }
            try
            {
                int rows = CountDataRows(workingSheet);
                CopySheetTo(workingSheet, LastInboxSheet, log, rows);
                string localRoot = ResolveLocalRoot(cfg);
                string remoteSheet = RemoteSheetPath(localRoot);
                if (!PathsEqual(remoteSheet, LastInboxSheet))
                {
                    CopySheetTo(workingSheet, remoteSheet, log, rows);
                }
                // Without a remote, the inbox/mirror sheet IS the server copy.
                if (!remote) { result.Delivered = true; }
            }
            catch (Exception ex)
            {
                log("SFTP push failed: " + ex.Message, "WARN");
                result.Note = "local copies failed: " + ex.Message;
            }

            if (!remote) { return result; }

            if (!verified)
            {
                log("SFTP push: the server's " + SheetFileName + " could NOT be fetched and merged — " +
                        "REMOTE PUSH SKIPPED so nothing the export added is overwritten " +
                        "(local copies updated; see the «sheet refresh (before-push)» line). " +
                        "These results are NOT on the server yet — fix SFTP before the next sync, " +
                        "which replaces the cache with the server copy", "WARN");
                result.Note = "remote push skipped — server copy not fetched/merged";
                return result;
            }
            if (staleCache)
            {
                log("SFTP push: new server rows were merged in, but the sheet came from a STALE cache " +
                        "(sync mode=cache-fallback) — REMOTE PUSH SKIPPED so existing rows are not " +
                        "replaced with yesterday's values; fix the sync (see the «was not downloaded» / " +
                        "«SFTP sheet get» lines)", "WARN");
                result.Note = "remote push skipped — sheet came from a stale cache";
                return result;
            }
            string note;
            if (!TrySftpCliUpload(cfg, workingSheet, log, out note))
            {
                log("SFTP remote push failed: " + note, "WARN");
                result.Note = "remote push failed — " + note;
            }
            else
            {
                log("SFTP remote push ok — " + note, "OK");
                result.Delivered = true;
                result.Note = "remote push ok — " + note;
            }
            return result;
        }

        private static bool HasRemoteHost(BotConfig cfg)
        {
            if (cfg == null || string.IsNullOrWhiteSpace(cfg.SftpHost)) { return false; }
            string h = cfg.SftpHost.Trim();
            return !string.Equals(h, "local", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(h, "folder", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(h, "offline", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool UsesRemoteCli(BotConfig cfg)
        {
            if (cfg == null || cfg.SftpOfflineMode) { return false; }
            return HasRemoteHost(cfg);
        }

        // Try modern OpenSSH defaults first. Forcing obsolete KEX/host-key lists
        // on current Windows OpenSSH often yields "Connection closed" even when
        // FileZilla / ping succeed.
        private static string[] SshClientOptionSets(int port)
        {
            string auth = "-o BatchMode=no" +
                          " -o PreferredAuthentications=password,keyboard-interactive" +
                          " -o PubkeyAuthentication=no" +
                          " -o IdentitiesOnly=yes" +
                          " -o NumberOfPasswordPrompts=3";
            string p = " -P " + port;
            return new string[]
            {
                auth + " -o StrictHostKeyChecking=accept-new" + p,
                auth + " -o StrictHostKeyChecking=no" + p,
                auth + " -o StrictHostKeyChecking=no" +
                    " -o KexAlgorithms=+diffie-hellman-group14-sha1,diffie-hellman-group-exchange-sha256" +
                    " -o HostKeyAlgorithms=+ssh-rsa" + p
            };
        }

        private static bool AuthLooksFailed(string text)
        {
            if (string.IsNullOrEmpty(text)) { return false; }
            return text.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("Authentication failed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("Too many authentication", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasUsefulListing(string listing)
        {
            if (string.IsNullOrWhiteSpace(listing) || AuthLooksFailed(listing)) { return false; }
            string[] lines = listing.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            int useful = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = (lines[i] ?? "").Trim();
                if (string.IsNullOrEmpty(line)) { continue; }
                if (line.StartsWith("sftp>", StringComparison.OrdinalIgnoreCase)) { continue; }
                if (line.IndexOf("Connection closed", StringComparison.OrdinalIgnoreCase) >= 0) { continue; }
                if (line.IndexOf("Connected to", StringComparison.OrdinalIgnoreCase) >= 0) { continue; }
                if (line.IndexOf("Couldn't", StringComparison.OrdinalIgnoreCase) >= 0) { continue; }
                if (line.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0) { continue; }
                useful++;
            }
            return useful > 0;
        }

        private static bool SoftDisconnectOk(int exitCode, string listing, string cacheSheet)
        {
            if (AuthLooksFailed(listing)) { return false; }
            if (!string.IsNullOrEmpty(cacheSheet) && File.Exists(cacheSheet)) { return true; }
            return exitCode != 0 && HasUsefulListing(listing);
        }

        private static void AppendCd(StringBuilder sb, string remoteInbox)
        {
            if (sb == null || string.IsNullOrEmpty(remoteInbox)) { return; }
            sb.AppendLine("cd " + remoteInbox);
        }

        private static int CountDocFolders(string docsRoot)
        {
            if (!Directory.Exists(docsRoot)) { return 0; }
            try { return Directory.GetDirectories(docsRoot).Length; }
            catch { return 0; }
        }

        private static void MirrorDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string dir in Directory.GetDirectories(src))
            {
                string name = Path.GetFileName(dir);
                string target = Path.Combine(dst, name);
                Directory.CreateDirectory(target);
                foreach (string file in Directory.GetFiles(dir))
                {
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
                }
            }
            foreach (string file in Directory.GetFiles(src))
            {
                File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), true);
            }
        }

        // Optional real SFTP via OpenSSH sftp.exe batch (host/user/password).
        private static bool TrySftpCliList(
            BotConfig cfg, Action<string, string> log, out string listing, out string note)
        {
            listing = "";
            note = "";
            string sftpExe = FindSftpExe();
            if (string.IsNullOrEmpty(sftpExe))
            {
                note = "sftp.exe not found (install OpenSSH Client)";
                return false;
            }

            string remoteInbox = ResolveRemoteInbox(cfg);
            string batch = Path.Combine(Path.GetTempPath(), "rpa-sftp-ls-" + Guid.NewGuid().ToString("N") + ".bat");
            string host = cfg.SftpHost.Trim();
            int port = cfg.SftpPort > 0 ? cfg.SftpPort : BotConfig.DefaultSftpPort;
            string user = string.IsNullOrWhiteSpace(cfg.SftpUser)
                ? Environment.UserName
                : cfg.SftpUser.Trim();

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("pwd");
            AppendCd(sb, remoteInbox);
            sb.AppendLine("ls");
            sb.AppendLine("bye");
            File.WriteAllText(batch, sb.ToString(), Encoding.ASCII);

            try
            {
                string inboxLabel = string.IsNullOrEmpty(remoteInbox) ? "(home)" : remoteInbox;
                log("SFTP probe → " + user + "@" + host + ":" + port + " inbox=" + inboxLabel +
                    (cfg != null && cfg.SftpOfflineMode ? " (Offline checkbox ignored for probe)" : ""), "INFO");
                log("inbox = remote folder that holds customer_kyc.csv + docs\\{NID}\\ — default 'inbox', or '.' for home", "INFO");
                int exitCode;
                if (!RunSftpBatch(sftpExe, port, batch, user, host,
                    cfg != null ? cfg.SftpPassword : "", 60000, out listing, out exitCode, out note))
                {
                    return false;
                }
                if (exitCode != 0 && !SoftDisconnectOk(exitCode, listing, null))
                {
                    note = "sftp exit=" + exitCode + " " + SanitizeSftpLog(listing);
                    return false;
                }
                if (exitCode != 0)
                {
                    log("SFTP session closed after listing (treated as OK) — " + SanitizeSftpLog(listing), "WARN");
                }
                note = "sftp CLI list ok";
                return true;
            }
            catch (Exception ex)
            {
                note = ex.Message;
                return false;
            }
            finally
            {
                try { File.Delete(batch); } catch { }
            }
        }

        private static bool TrySftpCliDownload(
            BotConfig cfg,
            string cacheSheet,
            string cacheDocs,
            Action<string, string> log,
            out string note)
        {
            note = "";
            string sftpExe = FindSftpExe();
            if (string.IsNullOrEmpty(sftpExe))
            {
                note = "sftp.exe not found";
                return false;
            }

            string remoteInbox = ResolveRemoteInbox(cfg);
            string batch = Path.Combine(Path.GetTempPath(), "rpa-sftp-" + Guid.NewGuid().ToString("N") + ".bat");
            string host = cfg.SftpHost.Trim();
            int port = cfg.SftpPort > 0 ? cfg.SftpPort : BotConfig.DefaultSftpPort;
            string user = string.IsNullOrWhiteSpace(cfg.SftpUser)
                ? Environment.UserName
                : cfg.SftpUser.Trim();

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("lcd " + QuoteSftp(Path.GetDirectoryName(cacheSheet)));
            AppendCd(sb, remoteInbox);
            sb.AppendLine("get " + SheetFileName + " " + Path.GetFileName(cacheSheet));
            sb.AppendLine("bye");
            File.WriteAllText(batch, sb.ToString(), Encoding.ASCII);

            try
            {
                // A failed `get` leaves yesterday's cache file in place, so `File.Exists`
                // below used to report a successful download that never happened — the run
                // then normalised and pushed the STALE sheet back over the remote one,
                // destroying whatever new records the export had added. Park the old file
                // so the download has to prove itself, and restore it if it does not.
                string parked = cacheSheet + ".prev";
                bool hadCache = false;
                try
                {
                    if (File.Exists(cacheSheet))
                    {
                        if (File.Exists(parked)) { File.Delete(parked); }
                        File.Move(cacheSheet, parked);
                        hadCache = true;
                    }
                }
                catch (Exception ex)
                {
                    log("SFTP: cannot park cached sheet — " + ex.Message, "WARN");
                }

                string listing;
                int exitCode;
                if (!RunSftpBatch(sftpExe, port, batch, user, host,
                    cfg != null ? cfg.SftpPassword : "", 120000, out listing, out exitCode, out note))
                {
                    RestoreParkedSheet(cacheSheet, parked, hadCache);
                    return false;
                }
                if (!File.Exists(cacheSheet))
                {
                    RestoreParkedSheet(cacheSheet, parked, hadCache);
                    note = "remote «" + SheetFileName + "» was not downloaded (sftp exit=" +
                        exitCode + ") — check the inbox folder name and the remote file name; " +
                        SanitizeSftpLog(listing);
                    log(note, "WARN");
                    return false;
                }
                try { if (File.Exists(parked)) { File.Delete(parked); } } catch { }
                // Same line the working builds print: proves the get actually landed.
                try
                {
                    FileInfo got = new FileInfo(cacheSheet);
                    log("SFTP sheet downloaded → " + cacheSheet + " (" + got.Length + " bytes)", "OK");
                }
                catch { }
                // Always record what sftp said about the sheet — a `get` that fails for any
                // reason (missing/renamed file, file locked by the export, read permission)
                // used to leave no trace at all in the log.
                log("SFTP sheet get: " + SanitizeSftpLog(listing, 400), "INFO");

                // Production inbox is kyc-imports/{NID}/image — not inbox/docs/{NID}.
                // A failed `get -r docs` used to abort the same batch and skip images.
                DownloadRemoteDocTrees(sftpExe, port, user, host,
                    cfg != null ? cfg.SftpPassword : "", remoteInbox, cacheDocs, cacheSheet, log);

                if (exitCode != 0)
                {
                    log("SFTP download finished with closed session — sheet saved", "WARN");
                }
                note = "sftp CLI " + user + "@" + host + ":" + port +
                    (string.IsNullOrEmpty(cfg.SftpPassword) ? " (key/agent)" : " (password)");
                return true;
            }
            catch (Exception ex)
            {
                note = ex.Message;
                return false;
            }
            finally
            {
                try { File.Delete(batch); } catch { }
            }
        }

        // Put the previous sheet back when the download did not deliver a new one, so the
        // cache-fallback path can still work — but the caller now knows it is stale.
        private static void RestoreParkedSheet(string cacheSheet, string parked, bool hadCache)
        {
            if (!hadCache) { return; }
            try
            {
                if (!File.Exists(cacheSheet) && File.Exists(parked))
                {
                    File.Move(parked, cacheSheet);
                }
                else if (File.Exists(parked))
                {
                    File.Delete(parked);
                }
            }
            catch { }
        }

        // Second session so a missing remote «docs» folder cannot abort the sheet get.
        private static void DownloadRemoteDocTrees(
            string sftpExe, int port, string user, string host, string password,
            string remoteInbox, string cacheDocs, string cacheSheet, Action<string, string> log)
        {
            if (string.IsNullOrEmpty(cacheDocs)) { return; }
            try { Directory.CreateDirectory(cacheDocs); } catch { }

            FlattenImportedDocs(cacheDocs, log);
            // Thousands of clients is the expected size — the only limit is a runaway guard,
            // and the scan walks the WHOLE sheet (not just the first N unsynced rows).
            const int MaxSheetNids = 100000;
            int skippedPulled = 0;
            List<string> nids = ReadSheetNationalIds(cacheSheet, MaxSheetNids, out skippedPulled);
            // `pending` only reports how many clients have an empty DESTINATION folder.
            // It must never gate the pull: a copy sitting in a fallback root
            // (…\docs\{NID}, …\kyc-imports\{NID}) used to make every client look
            // "already synced", so the destination was never filled and refreshed.
            List<string> pending = new List<string>();
            for (int i = 0; i < nids.Count; i++)
            {
                if (!ClientHasImagesExact(cacheDocs, nids[i])) { pending.Add(nids[i]); }
            }
            log("SFTP docs: destination=" + cacheDocs + " sheetNids=" + nids.Count +
                " skippedPulled=" + skippedPulled +
                " emptyDest=" + pending.Count + " withFiles=" + CountNidsWithImages(cacheDocs, nids), "INFO");
            if (skippedPulled > 0)
            {
                log("SFTP docs: " + skippedPulled +
                    " client(s) already CODES_PULLED not inventoried — their images are never attached again", "INFO");
            }
            if (nids.Count == 0)
            {
                log("SFTP docs: no national id could be read from «" + Path.GetFileName(cacheSheet) +
                    "» — nothing to pull (check the ID column name in the sheet)", "WARN");
                return;
            }
            if (nids.Count >= MaxSheetNids)
            {
                log("SFTP docs: sheet national ids capped at " + MaxSheetNids +
                    " — later rows are NOT pulled this run", "WARN");
            }

            // From kyc-imports, `ls {NID}` prints NID/file when images exist (empty dirs print nothing).
            // Then get NID/file NID/file — never get -r (Windows creates an empty folder).
            // Inventory EVERY sheet NID (not just the empty ones): the server copy is the
            // source of truth, so an existing local folder must still be re-fetched.
            string listBat = Path.Combine(Path.GetTempPath(), "rpa-sftp-ls-" + Guid.NewGuid().ToString("N") + ".bat");
            string getBat = Path.Combine(Path.GetTempPath(), "rpa-sftp-get-" + Guid.NewGuid().ToString("N") + ".bat");
            try
            {
                // One session for every client does not scale past a few hundred: 447 `ls`
                // already took ~125s, and the session had no timeout that could actually
                // fire. Inventory in chunks, merging the results.
                const int LsChunkNids = 200;
                int lsChunks = (nids.Count + LsChunkNids - 1) / LsChunkNids;
                Dictionary<string, List<string>> remote =
                    new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                int listExit = 0;
                for (int c = 0; c < lsChunks; c++)
                {
                    int from = c * LsChunkNids;
                    int to = Math.Min(nids.Count, from + LsChunkNids);
                    List<string> slice = nids.GetRange(from, to - from);
                    File.WriteAllText(listBat, BuildRemoteLsBatch(remoteInbox, slice), Encoding.ASCII);
                    string listing;
                    string note;
                    int listTimeout = Math.Max(120000, slice.Count * 2000);
                    RunSftpBatch(sftpExe, port, listBat, user, host, password, listTimeout,
                        out listing, out listExit, out note);
                    Dictionary<string, List<string>> part = ParseRemoteDocsByNid(listing);
                    int partFiles = CountMappedFiles(part);
                    MergeRemoteDocs(remote, part);
                    bool chunkOk = partFiles > 0;
                    log("SFTP inventory chunk " + (c + 1) + "/" + lsChunks + " nids=" + slice.Count +
                        " found=" + part.Count + " files=" + partFiles +
                        " (" + (listTimeout / 1000) + "s budget) " +
                        SanitizeSftpLog(chunkOk ? note : note + " " + listing, 200),
                        chunkOk ? "OK" : "WARN");
                }
                int remoteFiles = CountMappedFiles(remote);
                log("SFTP remote inventory files=" + remoteFiles + " nidsWithFiles=" + remote.Count, "INFO");

                if (remoteFiles == 0)
                {
                    log("SFTP remote inventory — no images under «" + (string.IsNullOrEmpty(remoteInbox) ? "(home)" : remoteInbox) +
                        "/{NID}» — check that the remote inbox folder really holds the {NID} folders", "WARN");
                    return;
                }

                int totalFiles = remoteFiles;
                log("SFTP docs get: nids=" + remote.Count + " files=" + totalFiles +
                    " dest=" + cacheDocs, "INFO");

                // One sftp session for every client used to hang/silently time out: a flat
                // 5-minute budget for ~900 gets, and no progress at all until it ended.
                // Pull in chunks and report each one, so a slow or failing chunk is visible
                // and a single bad client cannot stall the rest.
                const int ChunkNids = 40;
                List<string> keys = new List<string>(remote.Keys);
                int chunks = (keys.Count + ChunkNids - 1) / ChunkNids;
                int pulledNids = 0;
                for (int c = 0; c < chunks; c++)
                {
                    int from = c * ChunkNids;
                    int to = Math.Min(keys.Count, from + ChunkNids);
                    Dictionary<string, List<string>> part =
                        new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    for (int k = from; k < to; k++)
                    {
                        part[keys[k]] = remote[keys[k]];
                        try { Directory.CreateDirectory(Path.Combine(cacheDocs, keys[k])); } catch { }
                    }
                    int chunkFiles = CountMappedFiles(part);
                    File.WriteAllText(getBat, BuildNamedGetBatch(cacheDocs, remoteInbox, part), Encoding.ASCII);
                    string getListing;
                    string getNote;
                    int getExit = 0;
                    // 4s per file plus a base — a 40-client chunk is ~80 files ≈ 5 min worst case.
                    int getTimeout = Math.Max(120000, chunkFiles * 4000);
                    // Slack for filesystem timestamp granularity, so "refreshed" cannot be
                    // satisfied by a file that was already there before this chunk started.
                    DateTime chunkStart = DateTime.Now.AddSeconds(-2);
                    RunSftpBatch(sftpExe, port, getBat, user, host, password, getTimeout,
                        out getListing, out getExit, out getNote);
                    FlattenImportedDocs(cacheDocs, log);

                    int chunkOk = 0;
                    int chunkStale = 0;
                    int chunkEmpty = 0;
                    foreach (KeyValuePair<string, List<string>> kv in part)
                    {
                        string dir = Path.Combine(cacheDocs, kv.Key);
                        int n = CountFilesRecursive(dir);
                        int fresh = CountFilesWrittenSince(dir, chunkStart);
                        if (fresh > 0) { chunkOk++; pulledNids++; }
                        else if (n > 0)
                        {
                            // Files are there but none were rewritten: the get failed and
                            // the old copies are masking it.
                            chunkStale++;
                            log("SFTP get «" + kv.Key + "» NOT refreshed (files=" + n +
                                " dest=" + dir + ") — " + SanitizeSftpLog(getListing, 160), "WARN");
                        }
                        else
                        {
                            chunkEmpty++;
                            log("SFTP get «" + kv.Key + "» files=0 dest=" + dir +
                                " — " + SanitizeSftpLog(getListing, 160), "WARN");
                        }
                    }
                    log("SFTP docs chunk " + (c + 1) + "/" + chunks + " nids=" + part.Count +
                        " files=" + chunkFiles + " refreshed=" + chunkOk +
                        " stale=" + chunkStale + " empty=" + chunkEmpty +
                        " (" + (getTimeout / 1000) + "s budget) " + SanitizeSftpLog(getNote, 120),
                        chunkOk > 0 ? "OK" : "WARN");
                }
                log("SFTP named get done pulledNids=" + pulledNids + "/" + remote.Count +
                    " dest=" + cacheDocs, pulledNids > 0 ? "OK" : "WARN");
            }
            catch (Exception ex)
            {
                log("SFTP docs pull failed: " + ex.Message, "WARN");
            }
            finally
            {
                try { if (File.Exists(listBat)) { File.Delete(listBat); } } catch { }
                try { if (File.Exists(getBat)) { File.Delete(getBat); } } catch { }
            }
        }

        private static int CountFiles(string dir)
        {
            return CountFilesRecursive(dir);
        }

        private static int CountFilesRecursive(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { return 0; }
                int n = Directory.GetFiles(dir).Length;
                string[] subs = Directory.GetDirectories(dir);
                for (int i = 0; i < subs.Length; i++)
                {
                    n += CountFilesRecursive(subs[i]);
                }
                return n;
            }
            catch { return 0; }
        }

        // Files rewritten at or after `since` — the only proof that a `get` actually
        // landed, rather than an old copy from a previous run being counted as success.
        private static int CountFilesWrittenSince(string dir, DateTime since)
        {
            int n = 0;
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { return 0; }
                string[] files = Directory.GetFiles(dir);
                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        if (File.GetLastWriteTime(files[i]) >= since) { n++; }
                    }
                    catch { }
                }
                string[] subs = Directory.GetDirectories(dir);
                for (int i = 0; i < subs.Length; i++)
                {
                    n += CountFilesWrittenSince(subs[i], since);
                }
            }
            catch { }
            return n;
        }

        private static int CountMappedFiles(Dictionary<string, List<string>> map)
        {
            int n = 0;
            if (map == null) { return 0; }
            foreach (KeyValuePair<string, List<string>> kv in map)
            {
                if (kv.Value != null) { n += kv.Value.Count; }
            }
            return n;
        }

        // Fold one inventory chunk into the running map (the pull is chunked, the result is not).
        private static void MergeRemoteDocs(
            Dictionary<string, List<string>> into, Dictionary<string, List<string>> from)
        {
            if (into == null || from == null) { return; }
            foreach (KeyValuePair<string, List<string>> kv in from)
            {
                if (kv.Value == null) { continue; }
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    AddRemoteFile(into, kv.Key, kv.Value[i]);
                }
            }
        }

        private static Dictionary<string, List<string>> ParseRemoteDocsByNid(string listing)
        {
            Dictionary<string, List<string>> map =
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(listing)) { return map; }
            string currentNid = "";
            string[] lines = listing.Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = (lines[i] ?? "").Trim();
                if (line.Length == 0) { continue; }
                if (line.StartsWith("sftp>", StringComparison.OrdinalIgnoreCase))
                {
                    string cmd = line.Substring(5).Trim();
                    if (cmd.StartsWith("-", StringComparison.Ordinal)) { cmd = cmd.Substring(1).Trim(); }
                    if (cmd.StartsWith("ls ", StringComparison.OrdinalIgnoreCase))
                    {
                        string arg = cmd.Substring(3).Trim().Replace("\\", "/");
                        int slash = arg.LastIndexOf('/');
                        if (slash >= 0) { arg = arg.Substring(slash + 1); }
                        string digits = KycSheetAdapter.DigitsOnly(arg);
                        currentNid = digits.Length >= 10 ? digits : "";
                    }
                    continue;
                }
                if (line.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0) { continue; }
                string[] parts = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                for (int p = 0; p < parts.Length; p++)
                {
                    string token = parts[p].Replace("\\", "/");
                    int slash = token.LastIndexOf('/');
                    if (slash > 0)
                    {
                        string folder = token.Substring(0, slash);
                        string file = token.Substring(slash + 1);
                        int fs = folder.LastIndexOf('/');
                        if (fs >= 0) { folder = folder.Substring(fs + 1); }
                        string nid = KycSheetAdapter.DigitsOnly(folder);
                        if (nid.Length >= 10 && LooksLikeDocFile(file))
                        {
                            AddRemoteFile(map, nid, file);
                        }
                    }
                    else if (LooksLikeDocFile(token) && currentNid.Length >= 10)
                    {
                        AddRemoteFile(map, currentNid, token);
                    }
                }
            }
            return map;
        }

        private static void AddRemoteFile(Dictionary<string, List<string>> map, string nid, string file)
        {
            if (map == null || string.IsNullOrEmpty(nid) || string.IsNullOrEmpty(file)) { return; }
            List<string> files;
            if (!map.TryGetValue(nid, out files) || files == null)
            {
                files = new List<string>();
                map[nid] = files;
            }
            if (files.IndexOf(file) < 0) { files.Add(file); }
        }

        private static bool LooksLikeDocFile(string name)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOf('.') < 0) { return false; }
            string ext = Path.GetExtension(name);
            if (string.IsNullOrEmpty(ext)) { return false; }
            ext = ext.ToLowerInvariant();
            return ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".jfif" ||
                   ext == ".tif" || ext == ".tiff" || ext == ".bmp" || ext == ".gif" ||
                   ext == ".pdf" || ext == ".webp" || ext == ".heic" || ext == ".heif";
        }

        // get -r can land as dest\kyc-imports\{NID}\file — attach reads dest\{NID}\file.
        private static void FlattenImportedDocs(string dest, Action<string, string> log)
        {
            if (string.IsNullOrEmpty(dest) || !Directory.Exists(dest)) { return; }
            PromoteNestedIdFolders(Path.Combine(dest, "kyc-imports"), dest, log);
            PromoteNestedIdFolders(Path.Combine(dest, DocsRelative), dest, log);
        }

        private static void PromoteNestedIdFolders(string nested, string dest, Action<string, string> log)
        {
            if (string.IsNullOrEmpty(nested) || PathsEqual(nested, dest) || !Directory.Exists(nested))
            {
                return;
            }
            string[] dirs;
            try { dirs = Directory.GetDirectories(nested); }
            catch { return; }
            for (int i = 0; i < dirs.Length; i++)
            {
                string name = Path.GetFileName(dirs[i]);
                string digits = KycSheetAdapter.DigitsOnly(name);
                if (digits.Length < 10) { continue; }
                string[] files;
                try { files = Directory.GetFiles(dirs[i]); }
                catch { continue; }
                if (files == null || files.Length == 0) { continue; }
                string target = Path.Combine(dest, digits);
                try
                {
                    Directory.CreateDirectory(target);
                    for (int f = 0; f < files.Length; f++)
                    {
                        string to = Path.Combine(target, Path.GetFileName(files[f]));
                        File.Copy(files[f], to, true);
                    }
                    if (log != null)
                    {
                        log("docs flatten " + name + " → " + target + " (" + files.Length + ")", "OK");
                    }
                }
                catch (Exception ex)
                {
                    if (log != null) { log("docs flatten failed " + name + ": " + ex.Message, "WARN"); }
                }
            }
        }

        // The docs roots are the same for every NID of one sync: resolve them once.
        private static int CountNidsWithImages(string cacheDocs, List<string> nids)
        {
            if (nids == null) { return 0; }
            string[] roots = EffectiveDocsRoots(cacheDocs);
            int n = 0;
            for (int i = 0; i < nids.Count; i++)
            {
                if (ClientHasImages(roots, nids[i])) { n++; }
            }
            return n;
        }

        // Strict check: files directly in the destination root only. Used to decide what
        // the operator actually sees, never to skip a download.
        private static bool ClientHasImagesExact(string destRoot, string nid)
        {
            if (string.IsNullOrEmpty(nid) || string.IsNullOrEmpty(destRoot)) { return false; }
            try
            {
                string under = Path.Combine(destRoot, nid);
                return Directory.Exists(under) && CountFilesRecursive(under) > 0;
            }
            catch { return false; }
        }

        private static bool ClientHasImages(string[] roots, string nid)
        {
            if (string.IsNullOrEmpty(nid) || roots == null) { return false; }
            for (int i = 0; i < roots.Length; i++)
            {
                try
                {
                    string under = Path.Combine(roots[i], nid);
                    if (Directory.Exists(under) && CountFilesRecursive(under) > 0) { return true; }
                }
                catch { }
            }
            return false;
        }

        public static bool IsInternalCachePath(string path)
        {
            return !string.IsNullOrEmpty(path) &&
                   path.IndexOf("SftpCache", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // «مجلد المستندات» is taken verbatim: everything downstream — the pull
        // destination, the sheet's DocsCount, attach's primary lookup — keys on
        // <docsRoot>\{NID}. The sync logs the resolved destination, so a root that is one
        // level too high is visible in the run log instead of being silently rewritten.

        // Settings «مجلد المستندات» — never the hidden AppData SftpCache folder.
        public static string ResolveOperatorDocsRoot(BotConfig cfg)
        {
            string configured = cfg != null ? (cfg.ScansRoot ?? "").Trim() : "";
            if (!string.IsNullOrEmpty(configured) && !IsInternalCachePath(configured))
            {
                try { return Path.GetFullPath(configured); } catch { return configured; }
            }

            string inboxDocs = RemoteDocsPath(ResolveLocalRoot(cfg));
            if (!string.IsNullOrEmpty(inboxDocs))
            {
                try
                {
                    Directory.CreateDirectory(inboxDocs);
                    return Path.GetFullPath(inboxDocs);
                }
                catch { }
            }

            if (cfg != null && !string.IsNullOrEmpty(cfg.BaseDir))
            {
                string offline = Path.Combine(cfg.BaseDir, "OfflineInbox", InboxRelative, DocsRelative);
                try
                {
                    Directory.CreateDirectory(offline);
                    return Path.GetFullPath(offline);
                }
                catch { }
            }

            string fallback = cfg != null
                ? Path.Combine(cfg.BaseDir ?? "", "SftpCache", DocsRelative)
                : "";
            return fallback;
        }

        // Copy pulled images into Settings «مجلد المستندات» so attach reads the same path.
        private static string PublishDocsToConfigured(
            BotConfig cfg, string pulledDocs, string cacheDocs, Action<string, string> log)
        {
            string configured = ResolveOperatorDocsRoot(cfg);
            try { Directory.CreateDirectory(configured); } catch { }

            string source = !string.IsNullOrEmpty(pulledDocs) ? pulledDocs : cacheDocs;
            if (!string.IsNullOrEmpty(source) && Directory.Exists(source) && !PathsEqual(source, configured))
            {
                try
                {
                    MirrorDirectory(source, configured);
                    if (log != null)
                    {
                        log("docs synced → configured path " + configured, "OK");
                    }
                }
                catch (Exception ex)
                {
                    if (log != null) { log("docs copy to configured path failed: " + ex.Message, "WARN"); }
                }
            }

            if (cfg != null)
            {
                cfg.ScansRoot = configured;
            }
            LastDocsRoot = configured;
            return configured;
        }

        public static string[] EffectiveDocsRoots(string cacheDocs)
        {
            List<string> roots = new List<string>();
            AddIfDir(roots, LastDocsRoot);
            if (!string.IsNullOrEmpty(LastDocsRoot))
            {
                AddIfDir(roots, Path.Combine(LastDocsRoot, "kyc-imports"));
            }
            AddIfDir(roots, cacheDocs);
            if (!string.IsNullOrEmpty(cacheDocs))
            {
                AddIfDir(roots, Path.Combine(cacheDocs, "kyc-imports"));
                AddIfDir(roots, Path.Combine(cacheDocs, DocsRelative));
                AddIfDir(roots, Path.Combine(cacheDocs, InboxRelative, DocsRelative));
            }
            if (!string.IsNullOrEmpty(LastDocsRoot)) { AddIfDir(roots, LastDocsRoot); }
            return roots.ToArray();
        }

        private static void AddIfDir(List<string> roots, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || roots == null) { return; }
            try
            {
                if (!Directory.Exists(path)) { return; }
                string full = Path.GetFullPath(path);
                for (int i = 0; i < roots.Count; i++)
                {
                    if (string.Equals(roots[i], full, StringComparison.OrdinalIgnoreCase)) { return; }
                }
                roots.Add(full);
            }
            catch { }
        }

        // National ids of the sheet rows whose documents the pull may still need. A row
        // whose codes were already pulled (الحالة «سحب أكواد» / Status CODES_PULLED) is
        // skipped and counted in «skippedPulled»: its images are never attached again, and
        // one `ls` plus a re-download of every image per historical client made the sync
        // grow with the sheet's history instead of with its work.
        private static List<string> ReadSheetNationalIds(string sheetPath, int max, out int skippedPulled)
        {
            skippedPulled = 0;
            List<string> ids = new List<string>();
            if (string.IsNullOrEmpty(sheetPath) || !File.Exists(sheetPath) || max <= 0)
            {
                return ids;
            }
            try
            {
                string[] lines = File.ReadAllLines(sheetPath, Encoding.UTF8);
                if (lines.Length < 2) { return ids; }
                int col = 0;
                bool colFound = false;
                int statusAr = -1;
                int statusEn = -1;
                string header = lines[0] ?? "";
                string[] heads = CsvUtil.ParseLine(header);
                for (int h = 0; h < heads.Length; h++)
                {
                    string n = (heads[h] ?? "").Trim().Trim('"').TrimStart('\ufeff');
                    if (!colFound &&
                        (n.IndexOf("ID Number", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         n.IndexOf("NationalId", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         n.IndexOf("الرقم", StringComparison.Ordinal) >= 0))
                    {
                        col = h;
                        colFound = true;
                    }
                    else if (statusAr < 0 && n.IndexOf("الحالة", StringComparison.Ordinal) >= 0)
                    {
                        statusAr = h;
                    }
                    else if (statusEn < 0 && n.IndexOf("Status", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        statusEn = h;
                    }
                }
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length && ids.Count < max; i++)
                {
                    // Quoted names/addresses carry commas — a naive Split(',') shifts the
                    // national-id column and yields garbage ids for every later row.
                    string[] cells = CsvUtil.ParseLine(lines[i] ?? "");
                    if (col >= cells.Length) { continue; }
                    string id = KycSheetAdapter.DigitsOnly(cells[col].Trim().Trim('"'));
                    // A repeated NID is one client: dedupe so the inventory and the get
                    // batch do not fetch the same folder twice.
                    if (id.Length < 10 || !seen.Add(id)) { continue; }
                    if (IsPulledStatusCell(cells, statusAr) || IsPulledStatusCell(cells, statusEn))
                    {
                        skippedPulled++;
                        continue;
                    }
                    ids.Add(id);
                }
            }
            catch { }
            return ids;
        }

        private static bool IsPulledStatusCell(string[] cells, int col)
        {
            if (col < 0 || cells == null || col >= cells.Length) { return false; }
            return SheetSync.IsCodesPulledStatus(cells[col]);
        }

        private static string BuildRemoteLsBatch(string remoteInbox, List<string> nids)
        {
            StringBuilder sb = new StringBuilder();
            AppendCd(sb, remoteInbox);
            if (nids != null)
            {
                for (int i = 0; i < nids.Count; i++)
                {
                    // Leading '-' = ignore this command's failure. `sftp -b` aborts the
                    // whole batch on the first failed command, so one client with no
                    // remote folder used to kill the inventory for everyone after it.
                    if (!string.IsNullOrEmpty(nids[i])) { sb.AppendLine("-ls " + nids[i]); }
                }
            }
            sb.AppendLine("bye");
            return sb.ToString();
        }

        private static string BuildNamedGetBatch(
            string cacheDocs, string remoteInbox, Dictionary<string, List<string>> remote)
        {
            StringBuilder sb = new StringBuilder();
            AppendCd(sb, remoteInbox);
            if (remote != null)
            {
                foreach (KeyValuePair<string, List<string>> kv in remote)
                {
                    if (kv.Value == null) { continue; }
                    sb.AppendLine("lcd " + QuoteSftp(Path.Combine(cacheDocs, kv.Key)));
                    for (int i = 0; i < kv.Value.Count; i++)
                    {
                        string fn = kv.Value[i];
                        if (string.IsNullOrEmpty(fn)) { continue; }
                        // '-' keeps one failed file from aborting the remaining gets.
                        sb.AppendLine("-get " + kv.Key + "/" + fn + " " + fn);
                    }
                }
            }
            sb.AppendLine("bye");
            return sb.ToString();
        }

        // Remove the remote {NID} folders of clients that are finished (SheetPurge), in
        // SFTP mode only. Three passes over the requested NIDs, chunked like the pull:
        //   1. inventory (`ls`) — which folders hold document images;
        //   2. delete — `-rm` every listed image, then `-rmdir` the folder;
        //   3. inventory again — a `rm` prints nothing on success, so "not listed any
        //      more" is the only proof the folder is gone.
        // Only <inbox>/{NID}/<listed document image> is ever removed, and only folders the
        // inventory listed; a folder holding other files keeps them (rmdir fails, counted).
        // Whatever a pass could not reach or prove — stopped, auth failure, connection
        // lost — is reported in «Pending» so the next purge retries it.
        internal static RemoteDocsDeleteResult DeleteRemoteDocTrees(
            BotConfig cfg, List<string> nids, Action<string, string> log, Func<bool> isCancelled)
        {
            if (log == null) { log = delegate(string m, string l) { }; }
            RemoteDocsDeleteResult r = new RemoteDocsDeleteResult();
            r.NidsRequested = nids != null ? nids.Count : 0;
            if (nids == null || nids.Count == 0) { r.Ok = true; r.Note = "nothing to delete"; return r; }
            if (!UsesRemoteCli(cfg))
            {
                r.Ok = true;
                r.NotRemote = true;
                r.Note = "no remote inbox in this mode";
                return r;
            }
            string sftpExe = FindSftpExe();
            if (string.IsNullOrEmpty(sftpExe))
            {
                r.Note = "sftp.exe not found (install OpenSSH Client)";
                AddPending(r, nids, 0);
                return r;
            }

            List<string> wanted = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < nids.Count; i++)
            {
                string d = KycSheetAdapter.DigitsOnly(nids[i] ?? "");
                if (d.Length >= 10 && seen.Add(d)) { wanted.Add(d); }
            }
            if (wanted.Count == 0) { r.Ok = true; r.Note = "no usable national id"; return r; }

            string remoteInbox = ResolveRemoteInbox(cfg);
            string host = cfg.SftpHost.Trim();
            int port = cfg.SftpPort > 0 ? cfg.SftpPort : BotConfig.DefaultSftpPort;
            string user = string.IsNullOrWhiteSpace(cfg.SftpUser) ? Environment.UserName : cfg.SftpUser.Trim();
            string password = cfg != null ? cfg.SftpPassword : "";

            // 1) which folders hold images
            bool aborted;
            int covered;
            Dictionary<string, List<string>> remote = ListRemoteDocsChunked(
                sftpExe, port, user, host, password, remoteInbox, wanted,
                "SFTP docs delete inventory", log, out aborted, out covered);
            for (int i = covered; i < wanted.Count; i++) { r.Pending.Add(wanted[i]); }
            if (aborted)
            {
                r.Note = "inventory aborted — nothing deleted";
                log("SFTP docs delete: " + r.Note + " — " + r.Pending.Count + " NID(s) left for the next purge", "ERROR");
                return r;
            }

            // 2) delete
            List<string> keys = new List<string>(remote.Keys);
            r.NidsWithFiles = keys.Count;
            const int ChunkNids = 40;
            int chunks = (keys.Count + ChunkNids - 1) / ChunkNids;
            string delBat = Path.Combine(Path.GetTempPath(), "rpa-sftp-del-" + Guid.NewGuid().ToString("N") + ".bat");
            List<string> verify = new List<string>();
            try
            {
                for (int c = 0; c < chunks; c++)
                {
                    int from = c * ChunkNids;
                    int to = Math.Min(keys.Count, from + ChunkNids);
                    if (IsStopped(isCancelled)) { AddPending(r, keys, from); break; }
                    Dictionary<string, List<string>> part =
                        new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    for (int k = from; k < to; k++) { part[keys[k]] = remote[keys[k]]; }
                    int files = CountMappedFiles(part);
                    File.WriteAllText(delBat, BuildDeleteBatch(remoteInbox, part), Encoding.ASCII);
                    string listing;
                    string note;
                    int exitCode;
                    // 4s per file plus a base — same budget as the get chunks.
                    bool ran = RunSftpBatch(sftpExe, port, delBat, user, host, password,
                        Math.Max(120000, files * 4000), out listing, out exitCode, out note);
                    int rmErrors = CountLines(listing, "Couldn't delete");
                    int errors = CountDeleteErrors(listing);
                    r.DeleteErrors += errors;
                    r.FilesDeleted += files - Math.Min(files, rmErrors);
                    log("SFTP docs delete chunk " + (c + 1) + "/" + chunks + " nids=" + part.Count +
                        " files=" + files + " errors=" + errors,
                        errors > 0 ? "WARN" : "OK");
                    if (!ran)
                    {
                        // Timed out, killed or could not start: this chunk is unproven and the
                        // link is in doubt — stop here rather than fire more batches at it.
                        AddPending(r, keys, from);
                        r.Note = "delete stopped at chunk " + (c + 1) + " — " + note;
                        break;
                    }
                    for (int k = from; k < to; k++) { verify.Add(keys[k]); }
                }
            }
            finally
            {
                try { if (File.Exists(delBat)) { File.Delete(delBat); } } catch { }
            }

            // 3) prove it
            if (verify.Count > 0)
            {
                int verified;
                Dictionary<string, List<string>> left = ListRemoteDocsChunked(
                    sftpExe, port, user, host, password, remoteInbox, verify,
                    "SFTP docs delete verify", log, out aborted, out verified);
                for (int i = 0; i < verify.Count; i++)
                {
                    if (i >= verified) { r.Pending.Add(verify[i]); }
                    else if (left.ContainsKey(verify[i])) { r.Remaining.Add(verify[i]); }
                }
            }
            r.NidsOk = wanted.Count - r.Remaining.Count - r.Pending.Count;
            r.Ok = r.Pending.Count == 0 && string.IsNullOrEmpty(r.Note);
            log("SFTP docs delete done nids=" + wanted.Count + " withFiles=" + r.NidsWithFiles +
                " filesDeleted=" + r.FilesDeleted + " errors=" + r.DeleteErrors +
                " ok=" + r.NidsOk + " remaining=" + r.Remaining.Count + " pending=" + r.Pending.Count +
                (r.Note.Length > 0 ? " (" + r.Note + ")" : ""),
                r.Remaining.Count > 0 || r.Pending.Count > 0 ? "WARN" : "OK");
            if (r.Remaining.Count > 0)
            {
                log("SFTP docs delete: still on the server — " + Sample(r.Remaining) +
                " (retried by the next purge)", "WARN");
            }
            return r;
        }

        // `ls` every NID in chunks of 200 and merge the listings. «covered» is how many
        // NIDs got their listing before an abort, so the caller knows what is unknown.
        private static Dictionary<string, List<string>> ListRemoteDocsChunked(
            string sftpExe, int port, string user, string host, string password,
            string remoteInbox, List<string> nids, string label, Action<string, string> log,
            out bool aborted, out int covered)
        {
            aborted = false;
            covered = 0;
            Dictionary<string, List<string>> remote =
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            const int LsChunkNids = 200;
            int chunks = (nids.Count + LsChunkNids - 1) / LsChunkNids;
            string batch = Path.Combine(Path.GetTempPath(), "rpa-sftp-ls-" + Guid.NewGuid().ToString("N") + ".bat");
            try
            {
                for (int c = 0; c < chunks; c++)
                {
                    int from = c * LsChunkNids;
                    int to = Math.Min(nids.Count, from + LsChunkNids);
                    List<string> slice = nids.GetRange(from, to - from);
                    File.WriteAllText(batch, BuildRemoteLsBatch(remoteInbox, slice), Encoding.ASCII);
                    string listing;
                    string note;
                    int exitCode;
                    int timeout = Math.Max(120000, slice.Count * 2000);
                    bool ran = RunSftpBatch(sftpExe, port, batch, user, host, password, timeout,
                        out listing, out exitCode, out note);
                    // A listing that did not run is NOT "no files": stop, so an empty map is
                    // never mistaken for an empty remote folder.
                    if (!ran)
                    {
                        aborted = true;
                        log(label + " chunk " + (c + 1) + "/" + chunks + " did not run — " + note, "ERROR");
                        break;
                    }
                    Dictionary<string, List<string>> part = ParseRemoteDocsByNid(listing);
                    MergeRemoteDocs(remote, part);
                    covered = to;
                    log(label + " chunk " + (c + 1) + "/" + chunks + " nids=" + slice.Count +
                        " withFiles=" + part.Count + " files=" + CountMappedFiles(part), "INFO");
                }
            }
            finally
            {
                try { if (File.Exists(batch)) { File.Delete(batch); } } catch { }
            }
            return remote;
        }

        // `-rm {NID}/<image>` for every listed image, then `-rmdir {NID}`. Relative to the
        // remote inbox after `cd`. A name with a path separator or a non-document extension
        // is never written into the batch.
        private static string BuildDeleteBatch(string remoteInbox, Dictionary<string, List<string>> remote)
        {
            StringBuilder sb = new StringBuilder();
            AppendCd(sb, remoteInbox);
            if (remote != null)
            {
                foreach (KeyValuePair<string, List<string>> kv in remote)
                {
                    string nid = KycSheetAdapter.DigitsOnly(kv.Key);
                    if (nid.Length < 10 || kv.Value == null || kv.Value.Count == 0) { continue; }
                    int written = 0;
                    for (int i = 0; i < kv.Value.Count; i++)
                    {
                        string fn = kv.Value[i];
                        if (string.IsNullOrEmpty(fn) || fn.IndexOf('/') >= 0 || fn.IndexOf('\\') >= 0 ||
                            !LooksLikeDocFile(fn))
                        {
                            continue;
                        }
                        sb.AppendLine("-rm " + nid + "/" + fn);
                        written++;
                    }
                    if (written > 0) { sb.AppendLine("-rmdir " + nid); }
                }
            }
            sb.AppendLine("bye");
            return sb.ToString();
        }

        // A delete batch echoes only its commands; anything else it printed is a failure
        // report (OpenSSH: "Couldn't delete file: …", "Couldn't remove directory: …").
        private static int CountDeleteErrors(string listing)
        {
            if (string.IsNullOrEmpty(listing)) { return 0; }
            int n = 0;
            string[] lines = listing.Replace("\r", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = (lines[i] ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("sftp>", StringComparison.OrdinalIgnoreCase)) { continue; }
                if (line.IndexOf("Couldn't", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("failure", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    n++;
                }
            }
            return n;
        }

        private static int CountLines(string listing, string text)
        {
            if (string.IsNullOrEmpty(listing) || string.IsNullOrEmpty(text)) { return 0; }
            int n = 0;
            string[] lines = listing.Replace("\r", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if ((lines[i] ?? "").IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0) { n++; }
            }
            return n;
        }

        private static void AddPending(RemoteDocsDeleteResult r, List<string> nids, int from)
        {
            for (int i = from; i < nids.Count; i++) { r.Pending.Add(nids[i]); }
        }

        private static bool IsStopped(Func<bool> isCancelled)
        {
            try { return isCancelled != null && isCancelled(); }
            catch { return false; }
        }

        private static string Sample(List<string> values)
        {
            if (values == null || values.Count == 0) { return ""; }
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < values.Count && i < 5; i++)
            {
                if (i > 0) { sb.Append(", "); }
                sb.Append(values[i]);
            }
            if (values.Count > 5) { sb.Append(" … +").Append(values.Count - 5); }
            return sb.ToString();
        }

        private static bool TrySftpCliUpload(
            BotConfig cfg, string workingSheet, Action<string, string> log, out string note)
        {
            note = "";
            string sftpExe = FindSftpExe();
            if (string.IsNullOrEmpty(sftpExe))
            {
                note = "sftp.exe not found";
                return false;
            }
            string remoteInbox = ResolveRemoteInbox(cfg);
            string batch = Path.Combine(Path.GetTempPath(), "rpa-sftp-up-" + Guid.NewGuid().ToString("N") + ".bat");
            string host = cfg.SftpHost.Trim();
            int port = cfg.SftpPort > 0 ? cfg.SftpPort : BotConfig.DefaultSftpPort;
            string user = string.IsNullOrWhiteSpace(cfg.SftpUser)
                ? Environment.UserName
                : cfg.SftpUser.Trim();

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("lcd " + QuoteSftp(Path.GetDirectoryName(workingSheet)));
            AppendCd(sb, remoteInbox);
            sb.AppendLine("put " + Path.GetFileName(workingSheet) + " " + SheetFileName);
            sb.AppendLine("bye");
            File.WriteAllText(batch, sb.ToString(), Encoding.ASCII);

            try
            {
                string listing;
                int exitCode;
                if (!RunSftpBatch(sftpExe, port, batch, user, host,
                    cfg != null ? cfg.SftpPassword : "", 120000, out listing, out exitCode, out note))
                {
                    return false;
                }
                if (exitCode != 0 && AuthLooksFailed(listing))
                {
                    note = "sftp exit=" + exitCode + " " + SanitizeSftpLog(listing);
                    return false;
                }
                note = user + "@" + host + ":" + port + "/" +
                    (string.IsNullOrEmpty(remoteInbox) ? "" : remoteInbox + "/") + SheetFileName;
                return true;
            }
            catch (Exception ex)
            {
                note = ex.Message;
                return false;
            }
            finally
            {
                try { File.Delete(batch); } catch { }
            }
        }

        private static bool RunSftpBatch(
            string sftpExe, int port, string batch, string user, string host,
            string password, int timeoutMs, out string listing, out int exitCode, out string note)
        {
            listing = "";
            exitCode = -1;
            note = "";
            password = NormalizeSftpSecret(password);
            if (BotConfig.IsPlaceholderSftpPassword(password))
            {
                note = "SFTP password empty/placeholder — set the real password in Settings (same as sftp.exe)";
                return false;
            }
            string[] optionSets = SshClientOptionSets(port);
            string lastNote = "";
            for (int i = 0; i < optionSets.Length; i++)
            {
                string askPassCleanup = null;
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = sftpExe;
                    psi.Arguments = optionSets[i] + " -b \"" + batch + "\" " + user + "@" + host;
                    psi.UseShellExecute = false;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    psi.CreateNoWindow = true;
                    ApplyPasswordAskPass(psi, password, out askPassCleanup);
                    using (Process p = Process.Start(psi))
                    {
                        if (p == null)
                        {
                            lastNote = "failed to start sftp.exe";
                            continue;
                        }
                        // Read BOTH pipes while the child runs. Reading stdout to the end
                        // first deadlocks as soon as sftp fills the stderr buffer (≈4 KB):
                        // the child blocks on the write, stdout never closes, and the
                        // timeout below is never reached — the run just sits there.
                        StringBuilder outBuf = new StringBuilder();
                        StringBuilder errBuf = new StringBuilder();
                        p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                        {
                            if (e.Data == null) { return; }
                            lock (outBuf) { outBuf.AppendLine(e.Data); }
                        };
                        p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                        {
                            if (e.Data == null) { return; }
                            lock (errBuf) { errBuf.AppendLine(e.Data); }
                        };
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                        if (!p.WaitForExit(timeoutMs))
                        {
                            try { p.Kill(); } catch { }
                            try { p.WaitForExit(5000); } catch { }
                            lastNote = "sftp timeout after " + (timeoutMs / 1000) + "s";
                            continue;
                        }
                        // Flushes the async readers once the process has exited.
                        p.WaitForExit();
                        string stdout;
                        string stderr;
                        lock (outBuf) { stdout = outBuf.ToString(); }
                        lock (errBuf) { stderr = errBuf.ToString(); }
                        listing = (stdout ?? "") + "\n" + (stderr ?? "");
                        exitCode = p.ExitCode;
                    }
                    if (AuthLooksFailed(listing))
                    {
                        note = "sftp auth failed " + SanitizeSftpLog(listing);
                        return false;
                    }
                    if (exitCode == 0 || HasUsefulListing(listing) || SoftDisconnectOk(exitCode, listing, null))
                    {
                        note = "sftp ok";
                        return true;
                    }
                    lastNote = "sftp exit=" + exitCode + " " + SanitizeSftpLog(listing);
                }
                catch (Exception ex)
                {
                    lastNote = ex.Message;
                }
                finally
                {
                    CleanupAskPass(askPassCleanup);
                }
            }
            note = string.IsNullOrEmpty(lastNote) ? "sftp failed" : lastNote;
            return false;
        }

        private static string FindSftpExe()
        {
            string sftpExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"OpenSSH\sftp.exe");
            if (File.Exists(sftpExe)) { return sftpExe; }
            string beside = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                @"OpenSSH\sftp.exe");
            if (File.Exists(beside)) { return beside; }
            try
            {
                string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                string[] parts = pathEnv.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    string cand = Path.Combine(parts[i].Trim(), "sftp.exe");
                    if (File.Exists(cand)) { return cand; }
                }
            }
            catch { }
            return "";
        }

        private static string NormalizeSftpSecret(string password)
        {
            if (string.IsNullOrEmpty(password)) { return ""; }
            StringBuilder sb = new StringBuilder(password.Length);
            for (int i = 0; i < password.Length; i++)
            {
                char c = password[i];
                if (c == '\r' || c == '\n') { continue; }
                if (c >= '\u0660' && c <= '\u0669') { sb.Append((char)('0' + (c - '\u0660'))); continue; }
                if (c >= '\u06F0' && c <= '\u06F9') { sb.Append((char)('0' + (c - '\u06F0'))); continue; }
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        private static string ExtractAskPassExe(string root)
        {
            try
            {
                System.Reflection.Assembly asm = System.Reflection.Assembly.GetExecutingAssembly();
                Stream s = asm.GetManifestResourceStream("RpaUi.SftpAskPass");
                if (s == null) { return ""; }
                string dest = Path.Combine(root, "RpaSftpAskPass.exe");
                using (s)
                using (FileStream fs = File.Create(dest))
                {
                    s.CopyTo(fs);
                }
                return dest;
            }
            catch
            {
                return "";
            }
        }

        // OpenSSH ignores .cmd ASKPASS on Windows. Helper is embedded inside RPA-V1.exe.
        private static void ApplyPasswordAskPass(
            ProcessStartInfo psi, string password, out string cleanupRoot)
        {
            cleanupRoot = null;
            if (psi == null || string.IsNullOrEmpty(password)) { return; }
            string root = Path.Combine(Path.GetTempPath(), "rpa-askpass-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string pwFile = Path.Combine(root, "pw.txt");
            File.WriteAllText(pwFile, password, new UTF8Encoding(false));

            string askPass = ExtractAskPassExe(root);
            if (string.IsNullOrEmpty(askPass)) { return; }

            psi.EnvironmentVariables["RPA_SFTP_PWFILE"] = pwFile;
            psi.EnvironmentVariables["SSH_ASKPASS"] = askPass;
            psi.EnvironmentVariables["SSH_ASKPASS_REQUIRE"] = "force";
            psi.EnvironmentVariables["DISPLAY"] = "localhost:0";
            cleanupRoot = root;
        }

        private static void CleanupAskPass(string root)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) { return; }
            try { Directory.Delete(root, true); } catch { }
        }

        private static string SanitizeSftpLog(string text)
        {
            return SanitizeSftpLog(text, 240);
        }

        private static string SanitizeSftpLog(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text)) { return ""; }
            if (maxLen < 80) { maxLen = 80; }
            string t = text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (t.Length > maxLen) { t = t.Substring(0, maxLen) + "…"; }
            return t;
        }

        private static string QuoteSftp(string path)
        {
            if (string.IsNullOrEmpty(path)) { return path; }
            return path.Replace("\\", "/");
        }
    }
}
