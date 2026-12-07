// =============================================================================
//  ClassifySession.cs - state + sheet writes of one classify dialog session:
//  the manual decisions (جديد / سحب / رفض), the manual «مسحوب» mark, the
//  «رجوع» undo chain, and the trail navigation. The dialog (ClassifyForm) only
//  validates input and renders results — every sheet write and every piece of
//  session bookkeeping lives here so it is one soft-catch boundary.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Collections.Specialized;

namespace RbaCore
{
    // Result of one session operation. Ok is reserved exclusively for failures —
    // the end of the sheet is Ok=true / End=true, never an error. Callers branch
    // on the flags, never on string-comparing Note.
    public sealed class ClassifyResult
    {
        public bool Ok;         // false = the operation failed (Arabic Note)
        public bool Decided;    // ApplyDecision/MarkPulled: الحالة landed on the sheet
        public bool Undone;     // GoBack: a session decision was actually cleared
        public bool Wrapped;    // MoveNext jumped to the first pending row
        public bool End;        // MoveNext found the end of the sheet (NOT a failure)
        public string Note;     // Arabic when Ok == false; "" otherwise
        public string Nid;      // national id of the affected/shown row ("" when none)
        public string Decision; // label applied/undone: NEW|PULL|REJECTED|PULLED ("" when none)
        public int Index;       // row index after the operation (-1 when no rows)

        public ClassifyResult()
        {
            Ok = false;
            Decided = false;
            Undone = false;
            Wrapped = false;
            End = false;
            Note = "";
            Nid = "";
            Decision = "";
            Index = -1;
        }
    }

    public sealed class ClassifySession
    {
        // The pulled pair the robot's own pull path writes and
        // SheetSync.IsCodesPulledStatus recognises — same spellings, written here
        // only by the manual «مسحوب» decision. Never invent another spelling.
        public const string PulledAr = "سحب أكواد";
        public const string PulledEn = "CODES_PULLED";

        // Check-driver seam (Tools/ClassifySessionCheck.cs only): when non-null it
        // stands in for SheetSync.WriteClientStatus inside ApplyDecision so the
        // driver can force the partial-write branch (codes landed, status write
        // failed) deterministically. Always null in the product — read fresh per
        // call into a local.
        internal static Func<string, string, string, string, string, SheetUpdateResult> WriteStatusOverride;

        private readonly string _sheetPath;
        private readonly List<OrderedDictionary> _rows;
        private readonly Action<string, string> _log;
        private readonly List<int> _trail;
        private readonly Dictionary<int, SessionDecision> _decisions;
        private int _position;
        private int _index;
        private bool _finished;
        private int _classifiedCount;
        // The shown row carries the decision recorded MOST RECENTLY and no move has
        // happened since (a status write that failed after the codes landed; the
        // session also keeps the rule for its end-of-sheet state, although the dialog
        // closes there). Only then does «رجوع» undo it in place.
        // A forward move onto a row with an OLDER decision clears the flag: رجوع
        // then returns to the previous record instead of undoing that older one.
        private bool _decidedOnTip;

        // Session-internal bookkeeping for one decided row. The snapshot holds the
        // row's 12 result columns (Arabic + English keys) as they were BEFORE the
        // first decision of this session — «رجوع» writes it back verbatim,
        // empties included, آخر تحديث untouched (no fresh stamp on undo).
        private sealed class SessionDecision
        {
            public OrderedDictionary Snapshot;
            public string Label;  // NEW | PULL | REJECTED | PULLED (never written to the sheet)
            public string RowKey; // SheetPurge.RowKey(row): "R:<RowId>" else "N:<digits nid>" else ""
            public string Nid;    // trimmed NationalId of the row
        }

        public ClassifySession(string sheetPath, List<OrderedDictionary> rows, Action<string, string> log)
        {
            _sheetPath = sheetPath;
            _rows = rows ?? new List<OrderedDictionary>();
            _log = log ?? (delegate(string m, string l) { });
            _trail = new List<int>();
            _decisions = new Dictionary<int, SessionDecision>();
            _position = -1;
            if (_rows.Count > 0)
            {
                _trail.Add(0);
                _position = 0;
            }
            _index = _position;
            _finished = false;
            _classifiedCount = 0;
        }

        public string SheetPath { get { return _sheetPath; } }
        public List<OrderedDictionary> Rows { get { return _rows; } }
        public int Index { get { return _index; } }
        public int Position { get { return _position; } }
        public List<int> Trail { get { return _trail; } }
        public int ClassifiedCount { get { return _classifiedCount; } }
        public bool Finished { get { return _finished; } set { _finished = value; } }

        // «رجوع» has a previous trail entry to move to.
        public bool CanGoBack { get { return _position > 0; } }

        // «رجوع» undoes the shown row's decision IN PLACE: that decision is the
        // most recent one and the form never moved away from it — the end-of-sheet
        // «رجوع للتراجع عن آخر قرار» promise.
        public bool CanUndoCurrent
        {
            get
            {
                return _decidedOnTip && _index >= 0 && _decisions.ContainsKey(_index);
            }
        }

        public int CountPending()
        {
            int n = 0;
            for (int i = 0; i < _rows.Count; i++)
            {
                if (OperatorDecision.NeedsClassify(OperatorDecision.ReadStatus(_rows[i]))) { n++; }
            }
            return n;
        }

        public int FirstPendingIndex()
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                if (OperatorDecision.NeedsClassify(OperatorDecision.ReadStatus(_rows[i])))
                {
                    return i;
                }
            }
            return -1;
        }

        // The session decision label still applied on a row (NEW/PULL/REJECTED/PULLED)
        // or "" when the row carries none (or the index is out of range).
        public string SessionDecisionAt(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= _rows.Count) { return ""; }
            SessionDecision d;
            if (_decisions.TryGetValue(rowIndex, out d) && d != null)
            {
                return d.Label != null ? d.Label : "";
            }
            return "";
        }

        // ---- manual decision (جديد / سحب / رفض / مسحوب) --------------------------

        public ClassifyResult ApplyDecision(string statusAr, string statusEn, string decision,
            string code12, bool writeCode12, string rejectReason)
        {
            try
            {
                return ApplyDecisionCore(statusAr, statusEn, decision, code12, writeCode12, rejectReason);
            }
            catch (Exception ex)
            {
                // Last-resort boundary: an exception never escapes to a Click handler.
                ClassifyResult r = new ClassifyResult();
                r.Note = "تعذر حفظ القرار — " + ex.Message;
                Log("classify failed: " + ex.Message, "WARN");
                return r;
            }
        }

        private ClassifyResult ApplyDecisionCore(string statusAr, string statusEn, string decision,
            string code12, bool writeCode12, string rejectReason)
        {
            ClassifyResult r = new ClassifyResult();

            // Session guards — the form normally pre-validates too.
            if (_rows.Count == 0 || _index < 0 || _index >= _rows.Count)
            {
                r.Note = "لا يوجد صفوف للتصنيف";
                return r;
            }
            OrderedDictionary row = _rows[_index];
            string nid = CsvUtil.Get(row, "NationalId", "").Trim();
            if (nid.Length == 0)
            {
                r.Note = "هذا الصف بلا رقم قومي — لا يمكن تصنيفه";
                r.Index = _index;
                return r;
            }
            r.Nid = nid;
            r.Index = _index;

            if (statusAr == null) { statusAr = ""; }
            if (statusEn == null) { statusEn = ""; }
            string label = decision != null ? decision : "";
            string code = code12 != null ? code12 : "";
            string reject = rejectReason != null ? rejectReason : "";

            // The session is the single composer of the ملاحظات text: the «رفض: »
            // prefix is what makes WriteClientStatusLocked fill سبب الرفض.
            string notes;
            if (label == "REJECTED") { notes = "رفض: " + reject; }
            else if (label == "PULLED") { notes = "مسحوب يدويًا"; }
            else { notes = "تصنيف يدوي"; }

            // Step 1 — candidate snapshot: keep the ORIGINAL snapshot when the row
            // already carries a session decision; nothing is recorded into the map
            // until a write actually lands.
            SessionDecision existing;
            bool had = _decisions.TryGetValue(_index, out existing);
            OrderedDictionary snapshot = had && existing != null ? existing.Snapshot : SnapshotRow(row);
            string rowKey = SheetPurge.RowKey(row);

            // Step 2 — codes write, only when asked for and a code was typed.
            bool codesWritten = false;
            if (writeCode12 && code.Length > 0)
            {
                SheetUpdateResult cr = null;
                string codeReason = "";
                bool codeFailed = false;
                try
                {
                    cr = SheetSync.WriteClientCodes(_sheetPath, nid, code, code);
                    if (cr == null || cr.Updated <= 0)
                    {
                        codeFailed = true;
                        codeReason = "الصف لم يعد موجودًا في الشيت";
                    }
                }
                catch (Exception ex)
                {
                    codeFailed = true;
                    codeReason = ex.Message;
                }
                if (codeFailed)
                {
                    // Clean abort: nothing recorded, nothing counted, no move, and
                    // the codes are not mirrored into the in-memory row.
                    r.Note = "تعذر حفظ الكود على الشيت — " + codeReason;
                    Log("sheet CODE12 write failed: " + codeReason, "WARN");
                    return r;
                }
                codesWritten = true;
                SetRow(row, "كود 12", code);
                SetRow(row, "CODE12", code);
                SetRow(row, "الكود الموحد", code);
                SetRow(row, "NIN", code);
            }

            // Step 3 — status write.
            SheetUpdateResult sr = null;
            bool statusFailed = false;
            bool statusUnmatched = false;
            string statusReason = "";
            Func<string, string, string, string, string, SheetUpdateResult> writeStatus = WriteStatusOverride;
            try
            {
                if (writeStatus != null)
                {
                    sr = writeStatus(_sheetPath, nid, statusAr, statusEn, notes);
                }
                else
                {
                    sr = SheetSync.WriteClientStatus(_sheetPath, nid, statusAr, statusEn, notes);
                }
                if (sr == null || sr.Updated <= 0)
                {
                    statusFailed = true;
                    statusUnmatched = true;
                }
            }
            catch (Exception ex)
            {
                statusFailed = true;
                statusReason = ex.Message;
            }
            if (statusFailed)
            {
                if (codesWritten)
                {
                    // Partial write: the codes landed on the sheet but the status did
                    // not. The decision IS recorded (original snapshot, counted once)
                    // so رجوع can revert the stray codes too; الحالة stays unmirrored
                    // in memory; no move.
                    RecordDecision(_index, snapshot, label, rowKey, nid, had);
                    r.Note = "الكود حُفظ لكن الحالة لم تُحفظ على الشيت — أغلق ملف الشيت من Excel إن كان مفتوحًا ثم أعد المحاولة.";
                    Log("classify " + nid + " → " + statusAr + " — الحالة لم تُحفظ", "WARN");
                    return r;
                }
                if (statusUnmatched)
                {
                    r.Note = "تعذر حفظ القرار — الصف لم يعد موجودًا في الشيت.";
                    Log("sheet status write failed: الصف لم يعد موجودًا في الشيت", "WARN");
                }
                else
                {
                    // ReplaceWithRetry's message already carries the «أغلق الملف من
                    // Excel…» advice — pass it through, do not append it again.
                    r.Note = "تعذر حفظ القرار — " + statusReason;
                    Log("sheet status write failed: " + statusReason, "WARN");
                }
                return r;
            }

            // Step 4 — success: mirror the status (and the reject reason; the sheet
            // side gets it from the «رفض: » notes prefix), record/replace the
            // decision, count it only when the row previously carried none.
            SetRow(row, "الحالة", statusAr);
            SetRow(row, "Status", statusEn);
            if (reject.Length > 0)
            {
                SetRow(row, "سبب الرفض", reject);
                SetRow(row, "RejectReason", reject);
            }
            RecordDecision(_index, snapshot, label, rowKey, nid, had);
            Log("classify " + nid + " → " + statusAr +
                (codesWritten ? (" CODE12=" + code) : "") +
                (label == "REJECTED" ? (" reject=" + reject) : ""), "OK");

            // Step 5 — move on (MoveNext never fails).
            ClassifyResult mv = MoveNext();
            r.Ok = true;
            r.Decided = true;
            r.Note = "";
            r.Index = mv.Index;
            r.Wrapped = mv.Wrapped;
            r.End = mv.End;
            return r;
        }

        // «مسحوب» — the client's code was pulled manually outside the robot; the row
        // ends up exactly like a robot-pulled row so the robot never processes it
        // again (IsAlreadyProcessed). tracking.csv is deliberately NOT touched.
        public ClassifyResult MarkPulled(string code12, bool writeCode12)
        {
            return ApplyDecision(PulledAr, PulledEn, "PULLED", code12, writeCode12, "");
        }

        // ---- رجوع: undo the last decision, or move back over a skipped row --------

        public ClassifyResult GoBack()
        {
            try
            {
                return GoBackCore();
            }
            catch (Exception ex)
            {
                ClassifyResult r = new ClassifyResult();
                r.Note = "تعذر التراجع — " + ex.Message;
                Log("classify-undo failed: " + ex.Message, "WARN");
                return r;
            }
        }

        private ClassifyResult GoBackCore()
        {
            ClassifyResult r = new ClassifyResult();
            if (!CanGoBack && !CanUndoCurrent)
            {
                // The session refuses, not just the button.
                r.Note = "لا يوجد ما يمكن التراجع عنه";
                r.Index = _index;
                Log("undo refused: لا يوجد ما يمكن التراجع عنه", "WARN");
                return r;
            }

            // Target selection: the shown row's own decision, when it is the most
            // recent one and we never moved away (end state / failed status write),
            // is undone IN PLACE; otherwise the target is the previous trail entry —
            // a decision to undo, or a skipped row to revisit.
            bool inPlace = CanUndoCurrent;
            int targetIndex;
            SessionDecision target;
            if (inPlace)
            {
                targetIndex = _index;
                target = _decisions[_index];
            }
            else
            {
                targetIndex = _trail[_position - 1];
                target = _decisions.ContainsKey(targetIndex) ? _decisions[targetIndex] : null;
            }

            if (target != null)
            {
                string prev = CsvUtil.Get(target.Snapshot, "الحالة", "Status");
                if (prev.Trim().Length == 0) { prev = "(بلا قرار)"; }
                string undoNid = target.Nid != null ? target.Nid : "";
                string undoLabel = target.Label != null ? target.Label : "";

                SheetUpdateResult rr = null;
                bool failed = false;
                bool unmatched = false;
                string reason = "";
                try
                {
                    rr = SheetSync.RestoreClientResult(_sheetPath, undoNid, target.RowKey, target.Snapshot);
                    if (rr == null || rr.Updated <= 0)
                    {
                        failed = true;
                        unmatched = rr != null && rr.Unmatched == 1;
                    }
                }
                catch (Exception ex)
                {
                    failed = true;
                    reason = ex.Message;
                }
                if (failed)
                {
                    if (unmatched) { reason = "الصف لم يعد موجودًا في الشيت"; }
                    else if (reason.Length == 0)
                    {
                        // The default SheetUpdateResult (Updated=0, Unmatched=0) —
                        // RestoreClientResult's file guard: the sheet file is gone.
                        reason = "ملف الشيت غير موجود";
                    }
                    // No move: the decision, Position and count all stay as they were.
                    r.Note = unmatched
                        ? "تعذر التراجع — الصف لم يعد موجودًا في الشيت."
                        : ("تعذر التراجع — " + reason);
                    Log("classify-undo " + undoNid + " failed — " + reason, "WARN");
                    return r;
                }

                // Success: mirror every snapshot key (empties included) so the row
                // equals its pre-session state, then clear the decision and count.
                OrderedDictionary row = _rows[targetIndex];
                foreach (object k in target.Snapshot.Keys)
                {
                    string key = k as string;
                    if (string.IsNullOrEmpty(key)) { continue; }
                    object v = target.Snapshot[key];
                    SetRow(row, key, v != null ? v.ToString() : "");
                }
                _decisions.Remove(targetIndex);
                _classifiedCount--;
                _decidedOnTip = false;
                // The tip case keeps Position (same row re-shown); a target undo
                // moves back to the previous trail entry.
                if (!inPlace)
                {
                    _position--;
                }
                _index = _trail[_position];
                _finished = false;

                r.Ok = true;
                r.Undone = true;
                r.Index = _index;
                r.Nid = undoNid;
                r.Decision = undoLabel;
                Log("classify-undo " + undoNid + " ← " + prev + " (undone " + r.Decision + ")", "OK");
                return r;
            }

            // Plain navigation over a skipped row: no sheet write, no count change.
            _position--;
            _index = _trail[_position];
            _finished = false;
            _decidedOnTip = false;
            OrderedDictionary navRow = _rows[_index];
            string navNid = CsvUtil.Get(navRow, "NationalId", "").Trim();
            string navPrev = CsvUtil.Get(navRow, "الحالة", "Status");
            if (navPrev.Trim().Length == 0) { navPrev = "(بلا قرار)"; }
            r.Ok = true;
            r.Undone = false;
            r.Decision = "";
            r.Nid = navNid;
            r.Index = _index;
            Log("classify-undo " + navNid + " ← " + navPrev, "INFO");
            return r;
        }

        // ---- navigation (the form's Advance) --------------------------------------

        // MoveNext never fails: Ok=true / Note="" with End/Wrapped/Index describing
        // the move.
        public ClassifyResult MoveNext()
        {
            try
            {
                return MoveNextCore();
            }
            catch (Exception ex)
            {
                ClassifyResult r = new ClassifyResult();
                r.Note = "تعذر التنقل بين الصفوف — " + ex.Message;
                Log("classify move failed: " + ex.Message, "WARN");
                return r;
            }
        }

        private ClassifyResult MoveNextCore()
        {
            ClassifyResult r = new ClassifyResult();
            if (_rows.Count == 0 || _index < 0)
            {
                _finished = true;
                r.Ok = true;
                r.End = true;
                r.Index = _index;
                return r;
            }

            // A move forward collapses the redo part of the trail. Decisions on the
            // dropped entries stay applied on the sheet and stay counted — they
            // become undoable again if those rows are re-appended to the trail.
            if (_position < _trail.Count - 1)
            {
                _trail.RemoveRange(_position + 1, _trail.Count - _position - 1);
            }

            if (_index < _rows.Count - 1)
            {
                _index++;
                _trail.Add(_index);
                _position = _trail.Count - 1;
                _decidedOnTip = false;
            }
            else
            {
                int pending = FirstPendingIndex();
                if (pending >= 0)
                {
                    // Jump back to the first row without a decision (Wrapped=true is
                    // the form's signal for its jump message).
                    _trail.Add(pending);
                    _position = _trail.Count - 1;
                    _index = pending;
                    _decidedOnTip = false;
                    r.Wrapped = true;
                }
                else
                {
                    // End of the sheet: the shown row stays the trail tip with its
                    // decision still the most recent one, so «رجوع» undoes it in place.
                    _finished = true;
                    r.End = true;
                }
            }
            r.Ok = true;
            r.Index = _index;
            if (_index >= 0 && _index < _rows.Count)
            {
                r.Nid = CsvUtil.Get(_rows[_index], "NationalId", "").Trim();
            }
            return r;
        }

        // ---- helpers --------------------------------------------------------------

        // The 12 result columns (Arabic + English keys) exactly as the in-memory row
        // carries them NOW — each column on its own: الحالة and Status may differ
        // (a robot-coded row: «مكوّد» / CODED) or الحالة may be empty while Status
        // holds NEW (the case OperatorDecision.ReadStatus guards), and the undo must
        // give each column its own value back. A key the row does not carry
        // snapshots as "". Uses the OrdinalIgnoreCase comparer ReadCsv builds the
        // row dictionaries with.
        private static OrderedDictionary SnapshotRow(OrderedDictionary row)
        {
            OrderedDictionary snap = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
            for (int c = 0; c < SheetSync.ResultArabic.Length && c < SheetSync.ResultEnglish.Length; c++)
            {
                string ar = SheetSync.ResultArabic[c];
                string en = SheetSync.ResultEnglish[c];
                snap.Add(ar, CellText(row, ar));
                snap.Add(en, CellText(row, en));
            }
            return snap;
        }

        private static string CellText(OrderedDictionary row, string key)
        {
            if (row == null || !row.Contains(key)) { return ""; }
            object v = row[key];
            return v != null ? v.ToString() : "";
        }

        // Record or replace the session decision. A replace keeps the ORIGINAL
        // snapshot and never re-increments the count; a fresh decision takes the
        // snapshot passed in and counts exactly once. The decided row is the shown
        // row, so it becomes the in-place undo candidate until a move happens.
        private void RecordDecision(int rowIndex, OrderedDictionary snapshot, string label,
            string rowKey, string nid, bool had)
        {
            if (had)
            {
                SessionDecision keep = _decisions[rowIndex];
                if (keep != null) { keep.Label = label; }
                _decidedOnTip = rowIndex == _index;
                return;
            }
            SessionDecision d = new SessionDecision();
            d.Snapshot = snapshot;
            d.Label = label;
            d.RowKey = rowKey;
            d.Nid = nid;
            _decisions[rowIndex] = d;
            _classifiedCount++;
            _decidedOnTip = rowIndex == _index;
        }

        private static void SetRow(OrderedDictionary row, string key, string value)
        {
            if (row.Contains(key)) { row[key] = value; }
            else { row.Add(key, value); }
        }

        private void Log(string message, string level)
        {
            _log(message, level);
        }
    }
}
