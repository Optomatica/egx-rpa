// =============================================================================
//  ClassifyForm.cs - one client at a time: جديد / سحب / رفض / مسحوب + رجوع.
//  The form only validates input and renders; every sheet write and all session
//  bookkeeping (trail, undo snapshots, counters) lives in RbaCore.ClassifySession.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Windows.Forms;
using RbaCore;

namespace RbaUi
{
    public class ClassifyForm : Form
    {
        private readonly List<OrderedDictionary> _rows;
        private readonly Action<string, string> _log;
        private readonly BotConfig _cfg;
        private readonly ClassifySession _session;
        private Label _lblProgress;
        private Label _lblName;
        private Label _lblNid;
        private string _copyName = "";
        private string _copyNid = "";
        private Label _lblPhone;
        private Label _lblAddress;
        private Label _lblStatus;
        private TextBox _txtCode12;
        private ComboBox _cmbReject;
        private TextBox _txtRejectOther;
        private Label _lblRejectOther;
        private Button _btnBack;

        public int ClassifiedCount { get { return _session.ClassifiedCount; } }
        public bool Completed { get { return _session.Finished; } }

        public ClassifyForm(string sheetPath, List<OrderedDictionary> rows, Action<string, string> log)
            : this(sheetPath, rows, log, null)
        {
        }

        public ClassifyForm(
            string sheetPath, List<OrderedDictionary> rows, Action<string, string> log, BotConfig cfg)
        {
            _rows = rows ?? new List<OrderedDictionary>();
            _log = log ?? (delegate(string m, string l) { });
            _cfg = cfg;
            _session = new ClassifySession(sheetPath, _rows, _log);

            Text = "استعلام — جديد / سحب / رفض";
            RightToLeft = RightToLeft.Yes;
            // RightToLeftLayout hides ComboBox item text on WinForms.
            RightToLeftLayout = false;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ClientSize = new Size(680, 610);
            UiTheme.ApplyForm(this);

            _lblProgress = MakeLabel(16, 12, 648, 24, "Segoe UI Semibold", 11f);
            _lblName = MakeLabel(16, 44, 500, 32, "Segoe UI Semibold", 15f);
            _lblNid = MakeLabel(16, 82, 500, 24, "Segoe UI", 10.5f);
            Button btnSearchName = SideButton("بحث بالاسم", 528, 42);
            btnSearchName.Click += delegate { SearchInquiry(_copyName, "الاسم"); };
            Button btnSearchNid = SideButton("بحث بالرقم", 528, 80);
            btnSearchNid.Click += delegate { SearchInquiry(_copyNid, "الرقم القومي"); };
            _lblPhone = MakeLabel(16, 108, 588, 22, "Segoe UI", 10f);
            _lblAddress = MakeLabel(16, 132, 588, 40, "Segoe UI", 9.5f);
            _lblStatus = MakeLabel(16, 176, 588, 22, "Segoe UI", 10f);
            _lblStatus.ForeColor = UiTheme.InkMuted;

            Label codeHint = MakeLabel(16, 208, 588, 20, "Segoe UI", 9f);
            codeHint.Text = "الكود الموحد — مطلوب عند اختيار «سحب» (أي عدد من الأرقام) · اختياري عند «مسحوب»";

            _txtCode12 = new TextBox();
            _txtCode12.SetBounds(16, 230, 588, 30);
            _txtCode12.Font = new Font("Consolas", 13f);
            _txtCode12.MaxLength = 40;
            _txtCode12.RightToLeft = RightToLeft.No;
            _txtCode12.TextAlign = HorizontalAlignment.Left;
            Controls.Add(_txtCode12);

            Label rejectHint = MakeLabel(16, 270, 648, 20, "Tahoma", 9f);
            rejectHint.Text = "سبب الرفض — مطلوب عند اختيار «رفض» (أسباب أخرى = اكتب السبب)";

            _cmbReject = new ComboBox();
            _cmbReject.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbReject.FlatStyle = FlatStyle.Flat;
            _cmbReject.RightToLeft = RightToLeft.Yes;
            _cmbReject.Font = new Font("Tahoma", 11f);
            _cmbReject.SetBounds(16, 292, 648, 32);
            _cmbReject.IntegralHeight = false;
            _cmbReject.ItemHeight = 24;
            _cmbReject.DrawMode = DrawMode.OwnerDrawFixed;
            _cmbReject.DrawItem += DrawRejectItem;
            for (int i = 0; i < OperatorDecision.RejectReasons.Length; i++)
            {
                _cmbReject.Items.Add(OperatorDecision.RejectReasons[i]);
            }
            _cmbReject.SelectedIndexChanged += delegate { ApplyRejectOtherUi(); };
            Controls.Add(_cmbReject);

            _lblRejectOther = MakeLabel(16, 328, 648, 18, "Tahoma", 9f);
            _lblRejectOther.Text = "اكتب سبب الرفض (مطلوب عند «أسباب أخرى»)";
            _lblRejectOther.ForeColor = UiTheme.InkMuted;

            _txtRejectOther = new TextBox();
            _txtRejectOther.SetBounds(16, 348, 648, 28);
            _txtRejectOther.Font = new Font("Tahoma", 10.5f);
            _txtRejectOther.MaxLength = 240;
            Controls.Add(_txtRejectOther);
            ApplyRejectOtherUi();

            Button btnNew = BigButton("جديد", 16, 392, Color.FromArgb(30, 120, 80));
            btnNew.Click += delegate { Decide(OperatorDecision.NewAr, OperatorDecision.NewEn, false, false); };

            Button btnPull = BigButton("سحب", 226, 392, Color.FromArgb(30, 90, 160));
            btnPull.Click += delegate { Decide(OperatorDecision.PullAr, OperatorDecision.PullEn, true, false); };

            Button btnReject = BigButton("رفض", 436, 392, Color.FromArgb(150, 40, 50));
            btnReject.Click += delegate { Decide(OperatorDecision.RejectedAr, OperatorDecision.RejectedEn, false, true); };

            // «مسحوب» — the client's code was pulled by hand outside the robot; the
            // row leaves the robot's queue (sheet-only fact, tracking.csv untouched).
            Button btnPulled = UiTheme.MakeButton("مسحوب — تم سحب الكود يدويًا خارج الروبوت", false);
            btnPulled.SetBounds(16, 456, 648, 38);
            btnPulled.Click += delegate { MarkPulled(); };
            Controls.Add(btnPulled);

            Button btnSkip = UiTheme.MakeButton("تخطي الحالي", false);
            btnSkip.SetBounds(16, 558, 150, 34);
            btnSkip.Click += delegate { RenderDecisionResult(_session.MoveNext()); };
            Controls.Add(btnSkip);

            _btnBack = UiTheme.MakeButton("رجوع", false);
            _btnBack.SetBounds(180, 558, 236, 34);
            _btnBack.Enabled = false;
            _btnBack.Click += delegate { GoBack(); };
            Controls.Add(_btnBack);

            Button btnDone = UiTheme.MakeButton("إنهاء التصنيف", true);
            btnDone.SetBounds(430, 558, 174, 34);
            btnDone.Click += delegate
            {
                int left = CountPending();
                if (left > 0)
                {
                    DialogResult ask = MessageBox.Show(this,
                        "باقي " + left + " عميل بلا قرار من أصل " + _rows.Count +
                        ".\nإنهاء الآن يتركهم بلا قرار.\n\nإغلاق على كده؟",
                        "إنهاء التصنيف", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (ask != DialogResult.Yes) { return; }
                    _session.Finished = false;
                }
                else
                {
                    _session.Finished = true;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            Controls.Add(btnDone);

            ShowCurrent();
        }

        private Label MakeLabel(int x, int y, int w, int h, string font, float size)
        {
            Label l = new Label();
            l.SetBounds(x, y, w, h);
            l.Font = new Font(font, size);
            l.ForeColor = UiTheme.Ink;
            Controls.Add(l);
            return l;
        }

        private void DrawRejectItem(object sender, DrawItemEventArgs e)
        {
            e.DrawBackground();
            if (e.Index < 0 || _cmbReject == null) { return; }
            string text = _cmbReject.Items[e.Index] != null ? _cmbReject.Items[e.Index].ToString() : "";
            bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using (SolidBrush bg = new SolidBrush(selected ? Color.FromArgb(30, 90, 160) : Color.White))
            using (SolidBrush fg = new SolidBrush(selected ? Color.White : Color.FromArgb(30, 30, 30)))
            using (StringFormat sf = new StringFormat())
            {
                sf.Alignment = StringAlignment.Far;
                sf.LineAlignment = StringAlignment.Center;
                sf.FormatFlags = StringFormatFlags.DirectionRightToLeft;
                e.Graphics.FillRectangle(bg, e.Bounds);
                e.Graphics.DrawString(text, e.Font ?? _cmbReject.Font, fg, e.Bounds, sf);
            }
            e.DrawFocusRectangle();
        }

        private string SelectedRejectReason()
        {
            if (_cmbReject == null || _cmbReject.SelectedItem == null) { return ""; }
            string pick = _cmbReject.SelectedItem.ToString().Trim();
            string other = _txtRejectOther != null ? _txtRejectOther.Text : "";
            return OperatorDecision.FormatRejectReason(pick, other);
        }

        private void ApplyRejectOtherUi()
        {
            bool others = _cmbReject != null &&
                          OperatorDecision.IsOthersReject(
                              _cmbReject.SelectedItem != null ? _cmbReject.SelectedItem.ToString() : "");
            if (_txtRejectOther != null)
            {
                _txtRejectOther.Enabled = others;
                _txtRejectOther.BackColor = others ? Color.White : Color.FromArgb(240, 240, 240);
                if (!others) { _txtRejectOther.Text = ""; }
            }
            if (_lblRejectOther != null)
            {
                _lblRejectOther.Enabled = others;
            }
        }

        private void SelectRejectReason(string reason)
        {
            if (_cmbReject == null) { return; }
            string want = (reason ?? "").Trim();
            string extra = "";
            int hit = -1;
            if (OperatorDecision.IsOthersReject(want))
            {
                extra = OperatorDecision.OthersRejectDetail(want);
                for (int i = 0; i < _cmbReject.Items.Count; i++)
                {
                    string item = _cmbReject.Items[i] != null ? _cmbReject.Items[i].ToString() : "";
                    if (OperatorDecision.IsOthersReject(item)) { hit = i; break; }
                }
            }
            else if (want.Length > 0)
            {
                for (int i = 0; i < _cmbReject.Items.Count; i++)
                {
                    string item = _cmbReject.Items[i] != null ? _cmbReject.Items[i].ToString() : "";
                    if (string.Equals(item, want, StringComparison.Ordinal)) { hit = i; break; }
                }
            }
            _cmbReject.SelectedIndex = hit >= 0 ? hit : -1;
            ApplyRejectOtherUi();
            if (_txtRejectOther != null && OperatorDecision.IsOthersReject(want))
            {
                _txtRejectOther.Text = extra;
            }
        }

        // Small side button next to the name / national-id labels.
        private Button SideButton(string text, int x, int y)
        {
            Button b = UiTheme.MakeButton(text, false);
            b.SetBounds(x, y, 136, 30);
            Controls.Add(b);
            return b;
        }

        // The two buttons type the client's name / national id into «lookupSearchBox» in
        // «الإستعلام للتعديل» and press «lookupSearchBtn». Reading the result is the
        // operator's job; if the screen or its box is not on screen we say so in the log
        // and let them open it by hand instead of hunting for a control that is not there.
        private void SearchInquiry(string value, string label)
        {
            const string InfoNote =
                "[INFO] classify-search ({0}): افتح «الاستعلام للتعديل» يدويًا ثم اضغط زر البحث مرة أخرى";
            string term = value != null ? value.Trim() : "";
            if (term.Length == 0)
            {
                MessageBox.Show(this, "لا يوجد " + label + " للبحث عنه.", "بحث",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (_cfg == null)
            {
                MessageBox.Show(this,
                    "لا توجد إعدادات لفتح «الاستعلام للتعديل». افتحه يدويًا ثم اضغط زر البحث مرة أخرى.",
                    "بحث", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string reply = "تم البحث عن «" + term + "»";
            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            UseWaitCursor = true;
            try
            {
                IntPtr app = _cfg.App != null
                    ? FieldDiscovery.GetTargetAppWindow(
                        _cfg.App.WindowTitlePattern, _cfg.App.ExePath, false, 1)
                    : IntPtr.Zero;

                // Search whatever «الإستعلام للتعديل» is already open — the operator may
                // have opened it manually and the menu path may not be reachable.
                List<FieldSelector> selectors = LoadLookupSelectors();
                IntPtr screen = app != IntPtr.Zero
                    ? ClientLookup.FindOpenScreenForSearch(app, _cfg.App, selectors, _log)
                    : IntPtr.Zero;

                // Initialised because the short-circuit above can skip the
                // call that would assign it via «out note» (CS0165).
                string note = "";
                bool searched = screen != IntPtr.Zero &&
                    ClientLookup.SearchOnScreen(screen, selectors, term, _log, out note);

                if (searched)
                {
                    _log("classify-search (" + label + "): " + reply +
                        (string.IsNullOrEmpty(note) ? "" : " [" + note + "]"), "INFO");
                }
                else
                {
                    string hint = string.Format(InfoNote, label);
                    reply = hint;
                    _log(hint, "INFO");
                }
            }
            catch (Exception ex)
            {
                reply = string.Format(InfoNote, label) + "  —  " + ex.Message;
                _log(string.Format(InfoNote, label) + "  —  " + ex.Message, "WARN");
            }
            finally
            {
                Cursor = previous;
                UseWaitCursor = false;
            }

            if (_lblStatus != null) { _lblStatus.Text = reply; }
        }

        // selectors.csv holds «lookupSearchBox» / «lookupSearchBtn» as mapped in Setup.
        // A missing or unreadable file is not fatal — the search falls back to discovery.
        private List<FieldSelector> LoadLookupSelectors()
        {
            try
            {
                if (_cfg != null && !string.IsNullOrEmpty(_cfg.SelectorsPath) &&
                    System.IO.File.Exists(_cfg.SelectorsPath))
                {
                    return FieldDiscovery.ImportSelectors(_cfg.SelectorsPath);
                }
            }
            catch { }
            return new List<FieldSelector>();
        }

        private Button BigButton(string text, int x, int y, Color back)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, 168, 52);
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = back;
            b.ForeColor = Color.White;
            b.Font = new Font("Segoe UI Semibold", 13f);
            Controls.Add(b);
            return b;
        }

        private int CountPending()
        {
            return _session.CountPending();
        }

        private void ShowCurrent()
        {
            // رجوع lights up whenever there is a previous trail entry to move to, or
            // the shown trail tip carries a decision that can be undone in place.
            if (_btnBack != null)
            {
                _btnBack.Enabled = _session.CanGoBack || _session.CanUndoCurrent;
            }
            if (_rows.Count == 0 || _session.Index < 0 || _session.Index >= _rows.Count)
            {
                _lblProgress.Text = "لا يوجد عملاء";
                _lblName.Text = "";
                return;
            }
            int index = _session.Index;

            OrderedDictionary row = _rows[index];
            string name = CsvUtil.Get(row, "Name", "");
            string nid = CsvUtil.Get(row, "NationalId", "");
            string phone = CsvUtil.Get(row, "Mobile", "");
            string address = CsvUtil.Get(row, "Address", "");
            string status = OperatorDecision.ReadStatus(row);
            string code12 = CsvUtil.Get(row, "CODE12", "كود 12");
            if (string.IsNullOrWhiteSpace(code12))
            {
                code12 = CsvUtil.Get(row, "الكود الموحد", "NIN");
            }
            string reject = CsvUtil.Get(row, "سبب الرفض", "RejectReason");

            _lblProgress.Text = "عميل " + (index + 1) + " من " + _rows.Count +
                "  ·  هذه الجلسة " + ClassifiedCount +
                "  ·  بلا قرار " + CountPending();
            _copyName = (name ?? "").Trim();
            _copyNid = KycSheetAdapter.DigitsOnly(nid);
            if (_copyNid.Length == 0) { _copyNid = (nid ?? "").Trim(); }
            _lblName.Text = string.IsNullOrWhiteSpace(name) ? "(بدون اسم)" : name;
            _lblNid.Text = "الرقم القومي: " + nid;
            _lblPhone.Text = "الموبايل: " + phone;
            _lblAddress.Text = "العنوان: " + (string.IsNullOrWhiteSpace(address) ? "—" : address);
            _lblStatus.Text = "الحالة الحالية: " + (string.IsNullOrWhiteSpace(status) ? "(لم يُصنَّف — اختر قراراً)" : status);
            _txtCode12.Text = code12 ?? "";
            SelectRejectReason(reject);
            _txtCode12.Focus();
        }

        // Thin wrapper: the form validates (every MessageBox stays here), the session
        // composes the notes, writes the sheet and moves on.
        private void Decide(string statusAr, string statusEn, bool requireCode12, bool requireReject)
        {
            if (_rows.Count == 0) { return; }
            string nid = CsvUtil.Get(_rows[_session.Index], "NationalId", "").Trim();
            if (nid.Length == 0)
            {
                MessageBox.Show(this, "هذا الصف بلا رقم قومي — تخطّيه.", "تصنيف",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                RenderDecisionResult(_session.MoveNext());
                return;
            }

            string code12 = KycSheetAdapter.DigitsOnly(_txtCode12.Text);
            string reject = SelectedRejectReason();

            if (requireCode12)
            {
                if (code12.Length == 0)
                {
                    MessageBox.Show(this,
                        "اكتب الكود الموحد ثم سحب.",
                        "سحب", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _txtCode12.Focus();
                    return;
                }
            }

            if (requireReject)
            {
                if (reject.Length == 0)
                {
                    MessageBox.Show(this,
                        "اختَر سبب الرفض. إذا اخترت «أسباب أخرى» فاكتب السبب في الخانة ثم اضغط رفض.",
                        "رفض", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    if (_cmbReject != null && OperatorDecision.IsOthersReject(
                        _cmbReject.SelectedItem != null ? _cmbReject.SelectedItem.ToString() : ""))
                    {
                        if (_txtRejectOther != null) { _txtRejectOther.Focus(); }
                    }
                    else if (_cmbReject != null) { _cmbReject.Focus(); }
                    return;
                }
            }

            string decision = requireReject ? "REJECTED" : (requireCode12 ? "PULL" : "NEW");
            ClassifyResult r = _session.ApplyDecision(statusAr, statusEn, decision, code12, requireCode12, reject);
            RenderDecisionResult(r);
        }

        // «مسحوب» — the operator pulled this client's code by hand outside the robot.
        // One YesNo confirm (the row leaves the robot's queue and only the restricted
        // manual purge can bring it back after a server round-trip); the session then
        // writes the sheet only — tracking.csv is deliberately untouched.
        private void MarkPulled()
        {
            if (_rows.Count == 0) { return; }
            string nid = CsvUtil.Get(_rows[_session.Index], "NationalId", "").Trim();
            if (nid.Length == 0)
            {
                MessageBox.Show(this, "هذا الصف بلا رقم قومي — تخطّيه.", "تصنيف",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                RenderDecisionResult(_session.MoveNext());
                return;
            }

            DialogResult ok = MessageBox.Show(this,
                "تم سحب كود هذا العميل يدويًا خارج الروبوت؟ لن يعالجه الروبوت بعد الآن.",
                "مسحوب", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ok != DialogResult.Yes) { return; }

            string code12 = KycSheetAdapter.DigitsOnly(_txtCode12.Text);
            ClassifyResult r = _session.MarkPulled(code12, code12.Length > 0);
            RenderDecisionResult(r);
        }

        // «رجوع» — undo the last decision (or move back over a skipped row). The
        // session refuses with Ok=false when there is nothing to undo.
        private void GoBack()
        {
            ClassifyResult r = _session.GoBack();
            if (!r.Ok)
            {
                MessageBox.Show(this, r.Note, "تراجع", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            ShowCurrent();
            if (r.Undone)
            {
                _lblStatus.Text = "تم التراجع عن قرار «" + LabelAr(r.Decision) + "» — اختر القرار الصحيح";
            }
        }

        // Arabic label of a session decision label, for the undo status line only —
        // log lines keep the session's own formats, UI strings stay Arabic.
        private static string LabelAr(string decision)
        {
            if (decision == "NEW") { return "جديد"; }
            if (decision == "PULL") { return "سحب"; }
            if (decision == "REJECTED") { return "مرفوض"; }
            if (decision == "PULLED") { return "مسحوب"; }
            return decision != null ? decision : "";
        }

        // Shared rendering of one session result for the decision buttons and
        // «تخطي الحالي»: failure -> the session's Arabic note (nothing moved),
        // success -> re-render, the jump MessageBox on Wrapped, and on End the dialog
        // closes at once (the flow proceeds) — exactly as before «رجوع» existed.
        private void RenderDecisionResult(ClassifyResult r)
        {
            if (r == null) { return; }
            if (!r.Ok)
            {
                MessageBox.Show(this, r.Note, "تصنيف", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                ShowCurrent();
                return;
            }
            if (r.End)
            {
                // Last row left and nothing pending: close immediately so استعلام /
                // تكويد carry on — never park the robot on an open dialog. «رجوع»
                // covers every decision before this last one; the last row's decision
                // can still be changed on the next استعلام (it is shown with its status).
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
            ShowCurrent();
            if (r.Wrapped)
            {
                MessageBox.Show(this,
                    "خلصت الشيت وفي " + CountPending() + " بلا قرار — رجوع لأول صف فاضي.",
                    "استعلام", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
    }
}
