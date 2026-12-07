# EGX Client Coding RPA (RPA V1)

WinForms robot that takes KYC clients from an **SFTP inbox** (or a local offline folder), lets an operator **classify** each row, then drives the desktop **Coding** application (VB6) to add new clients, pull existing codes, attach documents, and **ترحيل (confirm)** saved news.

This README is the onboarding guide for **operations** and **engineers**. The shipped app UI is Arabic; domain words below stay in Arabic on purpose.

---

## What problem this solves

EGX client coding is still done in a legacy desktop app (`Coding.exe`). Staff used to:

1. Receive KYC files (sheet + ID photos).
2. Decide: new client, already coded (سحب), suspended, or reject.
3. Type the form by hand, attach scans, save, then confirm/ترحيل.

RPA V1 does the typing, document attach, pull-codes shortcuts, and confirm keys. **The operator still decides** جديد / سحب / مرفوض and enters the unified code for سحب. There is **no OCR / inquiry path** in the live operator flow.

Two buttons round the classify dialog out: **مسحوب** records a client whose code was already pulled by hand outside the robot (one Yes/No confirm, sheet-only — the robot skips that row from then on), and **رجوع** undoes the last decision by restoring the row exactly as it was before the session, so a wrong click no longer means restarting استعلام from the first row.

---

## Business flow

```mermaid
flowchart TD
  inbox[KYC inbox<br/>customer_kyc.csv + docs/NID]
  sync[Sync to local cache]
  classify[Classify each client]
  newNode[جديد — fill form + docs + save]
  pullNode[سحب — search code → table → F2/F9]
  skipNode[موقوف / مرفوض — skip Coding entry]
  confirm[ترحيل: confirm screen<br/>table + F2 + F9 × saved news]
  export[Optional daily period XML export]
  inbox --> sync --> classify
  classify --> newNode
  classify --> pullNode
  classify --> skipNode
  newNode --> confirm
  pullNode --> confirm
  skipNode --> confirm
  confirm --> export
```

### Operator decisions

| Decision | Arabic | What the robot does |
|---|---|---|
| New | جديد | Opens إدخال بيانات العملاء, fills fields, attaches JPG docs, saves |
| Pull | سحب | Opens سحب الأكواد, types CODE12, search → click table → F2 → F9 |
| Suspended | موقوف | Skips entry (can also be a **reject reason**) |
| Rejected | مرفوض | Writes status + reject reason; does not add the client |

ترحيل (confirm) runs **only if at least one جديد save succeeded**. F2/F9 is repeated **once per newly saved client**.

### Reject reasons (classify screen)

1. صورة بطاقة أوضح مطلوبة — Clearer ID  
2. كود مشابه/مكرر — Similar Code  
3. مستند ناقص مطلوب — Required Document  
4. نفس الكود باسم مختلف — Same Code Different Name  
5. مطلوب بطاقة الأب — Father ID  
6. مطلوب بيان/إقرار بالكود — Code Statement  
7. الاسم الخامس ناقص — Fifth Name  
8. بطاقة منتهية — Expired ID  
9. كود أوفلاين — Offline Code  
10. موقوف — Suspended  
11. أسباب أخرى — Others (**operator must type the text**)

Stored example for others: `أسباب أخرى: ختم غير واضح`.

---

## A real operator session

```mermaid
sequenceDiagram
  participant Op as Operator
  participant Rpa as RPA V1
  participant Sftp as SFTP or Offline folder
  participant Coding as Coding.exe
  Op->>Rpa: Start / استعلام or تكويد
  Rpa->>Sftp: Sync sheet + docs (unless offline)
  Rpa->>Rpa: Compose JPGs (B/W photo + stamp + signatures)
  Op->>Rpa: Classify rows جديد / سحب / رفض
  loop Each new client
    Rpa->>Coding: Menu → بيانات العملاء → fill → docs → save
  end
  loop Each pull client
    Rpa->>Coding: Menu → سحب الأكواد → search → table → F2 → F9
  end
  loop Once per saved جديد
    Rpa->>Coding: تأكيد بيانات العملاء → table → F2 → F9
  end
```

**Start modes**

- **استعلام** — walk the sheet and classify only (no Coding). The classify dialog (ClassifyForm) takes four decisions per client and supports undo:  
  - **جديد / سحب / مرفوض** — the operator decisions; سحب requires a code (any number of digits), رفض requires a reason.  
  - **مسحوب — تم سحب الكود يدويًا خارج الروبوت**: the client's codes were pulled by hand outside the robot, after a Yes/No confirm. It is a sheet-only fact (الحالة=«سحب أكواد», Status=CODES_PULLED, ملاحظات «مسحوب يدويًا», codes written only when typed): `tracking.csv` is **not** touched, the robot then skips the row (`IsAlreadyProcessed`), and only the restricted manual purge («تنظيف الصفوف المسحوبة») may remove it later under its age rules.  
  - **رجوع** — undo: clears the last decision by restoring the row's 12-column pre-session snapshot exactly — empty values included and the original آخر تحديث, never re-stamped — or moves back over a skipped row without touching the sheet. The restore matches by RowId first, then by national id, so it can never touch a same-NID twin appended by the before-push server merge.  
  - **End of sheet** — when the last row is left and nothing is pending, the dialog closes immediately and the flow proceeds, as before; «رجوع» covers every decision taken before that last one.  
- **تكويد** — run Coding against already classified rows.

---

## Technical architecture

```mermaid
flowchart LR
  subgraph ui [RbaUi]
    MainForm
    ClassifyForm
    SetupForm
  end
  subgraph core [RbaCore]
    OperatorFlow
    SftpInbox
    EntryTest
    ClientEntry
    PullCodes
    CodingPostSave
    DocImageCompose
  end
  subgraph win [Desktop]
    Win32Driver
    MenuNavigator
    FlexGridSurface
  end
  MainForm --> OperatorFlow
  OperatorFlow --> SftpInbox
  OperatorFlow --> ClassifyForm
  OperatorFlow --> EntryTest
  EntryTest --> ClientEntry
  EntryTest --> PullCodes
  EntryTest --> CodingPostSave
  ClientEntry --> Win32Driver
  PullCodes --> FlexGridSurface
  CodingPostSave --> MenuNavigator
```

| Area | Path | Role |
|---|---|---|
| Product UI | `RBA-CSharp/Ui/` | Dashboard, classify, setup, settings lock |
| Robot core | `RBA-CSharp/Core/` | Sync, fill, pull, confirm, sheets, SFTP |
| Lab Coding fake | `RBA-CSharp/CodingReplica/` | Win32-like menus to map without real Coding |
| Ship folder | `RPA-V1-Setup/` | Built `RPA-V1.exe` + Sample / OfflineInbox |
| Config template | `RBA-CSharp/release/bot-config.template.json` | Defaults for Coding titles + SFTP |
| Legacy VB6 dump | `Coding-Code-Project/` | Reference only — not the robot |

Runtime workspace (per machine): `%LocalAppData%\RPA-V1\`  
(`config\bot-config.json`, `config\settings.json`, `config\selectors.csv`, `SftpCache\`, `state\tracking.csv`).

Logs sit **beside the EXE** (`RPA-V1-Setup\logs\`), not only in AppData.

---

## Inbox layout (SFTP or offline)

Remote/local inbox expected shape:

```
inbox/
  customer_kyc.csv
  docs/
    {14-digit NID}/
      01.jpg
      02.jpg
```

- **Online SFTP:** host/user/password in Settings. Inbox folder name is configurable (template default `kyc-imports`).  
- **Offline:** checkbox **وضع Offline** — read `SftpLocalRoot\inbox` (or last `SftpCache`) and never call `sftp.exe`.  
- After pull, images are copied to cache, converted to JPG, resized, put on a **white canvas**, ID photo + stamp + both signatures converted to **black and white**.

**Ping ≠ SFTP.** ICMP can work while OpenSSH still closes (KEX/auth). Use **فحص المصدر** and read the run log for the file listing.

---

## First-time technical setup

1. Windows + .NET Framework 4.x (`csc` from `Microsoft.NET\Framework64\v4.0.30319`).  
2. OpenSSH Client if you use real SFTP (`sftp.exe`).  
3. Build:

```bat
cd RBA-CSharp
build-rpa-v1.cmd
```

Output: `RPA-V1-Setup\RPA-V1.exe`.

4. Optional lab: `release\Setup-LocalSftpLab.ps1` seeds `C:\RPA-SFTP\inbox` and can force `sftpHost=local`.  
5. Start **Coding.exe** (or `CodingReplica.exe` for mapping).  
6. Start `RPA-V1.exe`. Unlock **إعدادات** with the admin lock (do not put that secret in git).  
7. **فتح الإعداد…**  
   - Point to Coding EXE + window title pattern (`برنامج التكويد`).  
   - **اتصال تلقائي**.  
   - Capture menus (إدخال / سحب / تأكيد / فترة).  
   - Capture fields (skip retired lookup keys).  
   - Save window sizes.  
   - Save settings + field map (`selectors.csv`).

Without a good map, fill will miss controls and waste time on retries.

---

## Settings operators actually change

| Setting | Meaning |
|---|---|
| Host / User / Password / Inbox | Real SFTP |
| Offline | Local files only |
| Stamp + two signatures | Overlays composed onto every KYC image |
| Image width | Resize after sync (default 1100) |
| **Fill pace (ms)** | Speed vs stability — defaults stay safe for VB6 |
| **حذف المسحوب بعد (يوم)** | «تنظيف الصفوف المسحوبة» may remove a pulled row only this many days after its codes were pulled (default 2, at least 1 day; the KYC side reads results back from the sheet) |

Fill-pace defaults (do not lower blindly):

| Field | Default |
|---|---|
| Between fields | 700 |
| Settle | 550 |
| Between clients | 1100 |
| After save | 1300 |

Safer first experiment: 300 / 250 / 600 / 800. If combos or dates skip, raise again.

---

## Coding screens the robot touches

```mermaid
flowchart TD
  mdi[Coding MDI — برنامج التكويد]
  entry[بيانات العملاء]
  pull[سحب الأكواد]
  confirm[تأكيد بيانات العملاء قبل إرسالها للتكويد]
  period[عمليات التكويد خلال فترة]
  mdi --> entry
  mdi --> pull
  mdi --> confirm
  mdi --> period
```

- **Entry:** field map + document picker (JPG).  
- **Pull:** search box, search button, grid — **not** a “سحب cell”. Sequence is search → table click → F2 → F9.  
- **Confirm:** grid click + F2 + F9, repeated for `newSavedCount`.  
- **Period export:** dates + Export + XML path (daily schedule, not after every save).

RPA **must not attach to itself**. Titles like `RPA V1` / `روبوت تكويد` are skipped.

---

## Repo map for new engineers

```
EGX_Coding_Automation/
  README.md                 ← you are here
  RBA-CSharp/
    Core/                   robot logic
    Ui/                     WinForms
    CodingReplica/          fake Coding
    release/                templates + lab scripts
    build-rpa-v1.cmd        ship EXE
  RPA-V1-Setup/             built payload
  Coding-Code-Project/      VB6/twinBASIC dump of real Coding (reference)
```

Important core types:

- `OperatorFlow` — sync → classify → execute  
- `SftpInbox` — local mirror / sftp-cli / probe / push sheet back  
- `EntryTest` — per-row جديد / سحب / skip + post-save confirm  
- `ClientEntry` — fill + save  
- `PullCodes` — pull screen  
- `CodingPostSave` — ترحيل + period export  
- `OperatorDecision` — statuses + reject list
- `ClassifySession` — استعلام dialog session: the four decisions, the «رجوع» undo trail, and their sheet writes
- `ActionPace` — timings applied from `settings.json`

---

## Safety and hygiene

- Do not commit live `customer_kyc.csv` with real national IDs.  
- Do not commit admin lock secrets or real SFTP passwords in docs.  
- Operator path must not rewrite the sheet to `Sample\Test-Save-Client.csv`.  
- The server's `customer_kyc.csv` is never overwritten with an older copy: every push first fetches the server sheet and appends its new rows (`SheetMerge`). New rows are pulled at job start only — nothing refreshes the sheet while the operator classifies (the 15-minute refresh timer was removed on 2026-12-08). If the server copy cannot be fetched, the remote push is **skipped** — look for `REMOTE PUSH SKIPPED` and the `sheet refresh (before-push)` line in the log.  
- **Keeping the sheet small.** Every sync lists and re-fetches the documents of every client row; rows already `CODES_PULLED` are skipped by the inventory, but the sheet and every status write in it still grow with its history. «تنظيف الصفوف المسحوبة» (run tab) removes the pulled rows that are on the server as `CODES_PULLED` and older than the configured age: it fetches the server's rows **first**, shows the counts, backs the sheet up, pushes, and restores the sheet if the push does not reach the server. It also deletes the local `{NID}` folders (plus orphan ones), and in SFTP mode the server's `{NID}` folders — that part takes minutes per hundred clients; «إيقاف الجلسة» stops it and the next purge retries what is left. Removed rows are listed in `state\purged-rows.csv`.  
- Detailed action log is for diagnosis; turn it down when stable.  
- Inquiry/OCR helpers may still exist in code; **production classify is manual**.

---

## Typical first week

1. Read this file and click through MainForm tabs (تشغيل / تتبع / إعدادات).  
2. Map CodingReplica, then real Coding, save selectors.  
3. Run Offline with 1–2 lab rows: one جديد, one سحب.  
4. Confirm F2/F9 count matches saved news.  
5. Only then enable remote SFTP and فحص المصدر.  
6. Tune fill pace after a clean mapped run.

Questions to ask the floor team: inbox folder name, stamp/signature files, whether Coding titles match the template, and what “أسباب أخرى” examples they type.
