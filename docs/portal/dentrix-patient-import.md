# Dentrix patient and insurance import

Staff open **Patients → Import from Dentrix** (`/dentrix-import`), choose one
Dentrix patient export (CSV, up to 20 MB and 20,000 patients), review the
preview and import it.

## Trial copy, comparison, history and the go-live lock

Staff choose where to import: the **trial copy** (the default) or the **live practice**.

- **Trial copy.** The same database under the tenant ID `{practice}~trial`, which nobody signs in as, so trial
  records never reach the live patient list, schedule or billing. **Empty the trial copy** deletes its patients,
  plans and links, and keeps its history. The page shows its counts and issues; there is no way yet to browse
  trial patients as if they were live.
- **Compare.** Choose the same kind of report and compare instead of importing. It lists people or plans in only
  one place, and names the fields that differ without showing their values. Use the full patient report, because
  anyone missing from it is listed. Staff can also type the patient totals Dentrix shows on screen, which catches
  patients the export left out. Comparing changes nothing except the history. Patients added in CDO first are not
  counted as differences.
- **History.** Every completed import and comparison is saved (`ImportRuns`) with the file name, a SHA-256 of the
  file, who ran it, when, the row count, the result and the rows to review. Issues hold row and chart numbers,
  never names. Import history is saved in the same transaction as the data, so a failed import leaves no entry.
  Fee schedule imports are recorded too, in the live practice's history.
- **Go-live lock.** An administrator locks imports on the first day the practice works in CDO (`ImportLocks`).
  Patient and insurance imports into the live practice are then refused, because an import replaces names, birth
  dates, statuses, addresses and coverage with Dentrix's values. Comparing, the trial copy and fee schedules still
  work. An administrator can unlock.

An import can't be undone. Rehearse it in the trial copy first.

SQLite migration: `AddImportRuns`. `EnsureCreated` PostgreSQL installations get both tables at startup.

## What the export needs

Dentrix lets the practice choose and order export columns, so the importer
matches columns by name (case, spaces and punctuation are ignored) and skips any
title or print-option lines above the header row. Required columns:

- `First Name`, `Last Name`, `Birth Date`/`Date of Birth` (`M/D/YYYY` or `YYYY-MM-DD`)

`Chart Number` (also `Chart #`, `Patient ID`) is used when present. The Dentrix
Ascend patient report leaves it blank for many patients (about 60% of 3rd Set
Smiles' patients), so those are linked by a hash of name and birth date instead.
When Dentrix later assigns a chart number, the next import moves the link to it
and keeps the same CDO patient. A second row with the same name and birth date
is skipped for review.

Optional patient columns: `MI`, `Preferred Name`, `Gender`, `Home Phone`
or `Phone Numbers` (Ascend's comma-separated list: the first is primary and the
second is secondary), `Mobile Phone`, `Email`, `Address 1`, `Address 2`, `City`,
`State`, `Zip`/`Postal Code`, `Status`/`Patient Status` (`NEW` and `ACTIVE`
are active).

The Ascend patient report carries no insurance columns. Import insurance
afterwards from the Ascend **Patient Insurance** report (Power Reporting),
exported as CSV. The page recognizes it by its `Subscriber ID #` and
`Payer ID` columns.

Insurance columns, prefixed with `Prim`/`Primary` or `Sec`/`Secondary`
(for example `Prim Ins Carrier Name`): `Carrier Name`, `Payor ID`,
`Subscriber ID`, `Group Number`, `Relation`, `Subscriber Name`
(`Last, First`) or `Subscriber First Name`/`Subscriber Last Name`,
`Subscriber Birth Date`, `Effective Date`.

The preview lists the recognized columns and the ignored ones, so a misnamed
column is visible before anything is saved. **SSN columns are never read.**

## Ascend Patient Insurance report

One row per patient plan: `Insurance Carrier`, `Payer ID`, `Insurance Plan`,
`Plan Address`, `Patient` (`Last, First Middle`), `Subscriber ID #`,
`Subscriber` (`Last, First`), `Birth Date` (the patient's).

- Rows are matched to imported patients by chart number when the report has
  one, otherwise by last name, first word of the first name (the report adds
  middle names) and birth date. Unmatched or ambiguous rows are listed.
- A patient whose subscriber is someone else is treated as `Other`. The
  coverage needs the subscriber's birth date, from `Subscriber Birth Date`
  or from the subscriber's own patient record when exactly one patient has
  that name.
- With no order column, a patient with one plan gets it as primary. A
  patient with several plans is listed for review until the report includes
  `Insurance Plan Order` or `Coverage Order` (`1`/`2`, `Primary`/`Secondary`).
- Optional columns used when present: `Chart Number`, `Coverage Order`,
  `Relationship`, `Group Number`, `Subscriber Birth Date`.
- `Insurance Plan Order` (1/2) sets primary and secondary, and
  `Plan Order Start Date` the coverage's effective date. Rows whose
  `Plan Order End Date` or `Date (Cov. End)` is before today are old plans
  and are not imported. The preview counts them.

Against the 3rd Set Smiles export with plan order (383 rows, 35 of them
ended plans), this imports 340 coverages for 334 patients. The 8 rows left
for review are 3 carriers with no payer ID, 2 patients not in the patient
list, and 3 dependents whose subscriber isn't a patient.

## Behaviour

- The import is one transaction: it saves everything or nothing.
- Each patient is linked to its Dentrix chart number, or name/birth-date hash (`ImportedRecordLinks`).
  Importing again updates the same patients, so the practice can re-import up
  to cutover.
- A patient already in CDO (for example booked online) with the same first
  name, last name and birth date, and not yet linked, is adopted rather than
  duplicated. Ambiguous matches create a new patient.
- Blank email, phone or address cells don't erase details already in CDO.
- Coverage is imported only when it can be sent to Stedi: an electronic payer
  ID (up to 10 characters), a subscriber ID, and, when the patient isn't the
  subscriber, the subscriber's name and birth date. If the relation column is
  missing and the subscriber name differs from the patient, the coverage is
  treated as "Other" rather than "Self". Anything else is listed by row and
  chart number to fix in Dentrix or on the patient's chart.
- Carriers are matched to CDO payers by payer ID. Unknown payer IDs are added
  to the payer list under the carrier name; check them under Claims → Payers
  (the Stedi directory import can replace the name) before running eligibility.
- If Dentrix lists a different plan or subscriber ID for the primary or
  secondary slot, the old CDO coverage is ended today and the new one added.
  Changed group or subscriber details update the coverage and clear its last
  eligibility result. A slot with no Dentrix insurance leaves CDO coverage alone.

Exports contain PHI and must not be checked into the repository or attached to
issues. Import issues identify rows by row number and chart number only.

SQLite migration: `AddImportedRecordLinks`. PostgreSQL installations using
`EnsureCreated` receive the matching table and indexes at startup.

## Dentrix migration plan for 3rd Set Smiles

Ordered by what intake, eligibility (270/271 through Stedi) and treatment
estimates need first.

| # | Data | Status | Approach |
|---|------|--------|----------|
| 1 | Fee schedules | Done (#110) | `/fee-schedules` CSV import, practice default overlays CDT picker |
| 2 | Patients, then insurance | Done (#117, this change) | `/dentrix-import`: patient report, then the Patient Insurance report |
| 3 | Providers (NPI, name, license, TIN) | Next | Few records: enter on the Providers page. Every appointment provider needs a 10-digit NPI or eligibility returns Needs info |
| 4 | Benefits (deductibles, maximums, coverage %) | Not imported | Run a fresh Stedi eligibility check per patient after step 2 rather than copying Dentrix coverage tables, which are often stale |
| 5 | Future appointments | Planned | Dentrix appointment list export, linked by chart number and provider, so verification runs before visits |
| 6 | Pending treatment plans | Planned | Dentrix treatment plan export (code, tooth, surface, fee, status), linked by chart number; estimates then use the saved benefits |
| 7 | Account balances | At cutover | Opening balance per guarantor on cutover day, not full ledger history |
| 8 | Clinical notes, perio, images | Out of scope | Keep Dentrix available read-only for history |

Cutover: import 1–2 now and re-import as often as needed; on cutover day
re-import 2, import 5–7, then stop entering data in Dentrix.
