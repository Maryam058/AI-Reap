# ADR-004 — SRS document versions

Status: Phases 1–5 implemented (uncommitted). Four migrations, none applied to any shared database: `20261202104258_AddSrsDocumentVersions`, `20261202120124_AddSrsVersionStaging`, `20261202125129_AddSrsChangeReview`, `20261203072634_AddIdempotencyRecords` (phase 5). All additive.

## Model

- Each version of an SRS document is a `RequirementSource`. Version 1 is any source with `DocumentGroupId = NULL` — every ordinary source, and every source that existed before versions — so no existing row is changed.
- A later version has `DocumentGroupId` = the version-1 source's `Id`, `VersionNumber` ≥ 2, and a `ProcessingStatus`:
  `Uploaded (0) → Processing (1) → Processed (2) | Failed (3)`, and `Uploaded | Failed → Withdrawn (4)`.
- Two notions are kept apart (phase 3): the **latest compared version** (latest `Processed`, else version 1) and the **active baseline** (the latest compared version whose review is complete, else version 1). Comparing a version never makes it the baseline.
- A later version is never processed as a separate source: every whole-source AI operation refuses it (`SrsVersions.EnsureWholeSourceProcessingAllowed`, HTTP 409, before any AI call).
- Lifecycle evidence counts requirement documents (version-1 rows), not versions. The lifecycle review lists every version as an upload of the same document ("SRS version N uploaded") and counts only documents as "sources added".

## Database guarantees

| Rule | Enforced by |
|---|---|
| Version numbers unique per document, never reused | `IX_RequirementSources_DocumentGroupId_VersionNumber` (unique, filtered `DocumentGroupId IS NOT NULL`) |
| At most one version per document waiting (Uploaded or Processing) | `IX_RequirementSources_DocumentGroupId_Pending` (unique, filtered `ProcessingStatus IN (0, 1)`) |
| Version columns consistent (all null, or group + number ≥ 2 + status) | `CK_RequirementSources_Version` |
| An earlier version cannot be deleted from under a later one | FK `DocumentGroupId → RequirementSources.Id`, `ON DELETE NO ACTION` |
| A status change is made from the status the caller read | `ProcessingStatus` is an EF concurrency token (checked in the UPDATE's `WHERE`; no schema change) |

## Concurrency requirements for the Uploaded → Processing transition (Phase 2)

Withdrawal (`Uploaded | Failed → Withdrawn`) and the start of processing (`Uploaded → Processing`, or `Failed → Processing` on retry) compete for the same row. Exactly one may succeed. Phase 2 must:

1. **Claim before working.** Start processing by saving `ProcessingStatus = Processing` on the tracked row read as `Uploaded`/`Failed`, *before* any extraction, comparison or AI call. The concurrency token makes the UPDATE affect no row when the status changed since the read; EF raises `DbUpdateConcurrencyException`.
2. **Treat a lost claim as "not mine".** On `DbUpdateConcurrencyException` (or when the re-read status is not `Uploaded`/`Failed`), do nothing further and answer 409 ("this version was withdrawn or is already being processed"). Never retry the claim blindly over a `Withdrawn` row.
3. **Never write the status without the token.** No raw `UPDATE … SET ProcessingStatus` and no `ExecuteUpdate` that omits `WHERE ProcessingStatus = <read value>`. Detached updates must attach with the original status value.
4. **Withdrawal refuses `Processing`.** Already implemented (`SrsVersionService.WithdrawAsync`): it checks the status it read and relies on the same token for the race (`DbUpdateConcurrencyException` → 409, nothing saved).
5. **Finish from `Processing` only.** `Processing → Processed` and `Processing → Failed` are saved with the token too, so a finish can never overwrite a different state. Results (staged requirements, comparison rows) are written in the same transaction as `Processed`, so a version is never current without its results, and a failure leaves no partial results visible.
6. **Recover abandoned claims explicitly.** A process that dies leaves `Processing`. Recovery (e.g. a lease with an expiry, as `AiChunkRun` uses) moves it to `Failed` through the same token-checked save; it never deletes the version and never starts a second processing while the first lease is valid.
7. **One processing per document.** The pending index already allows only one `Uploaded`/`Processing` version per document; the claim in (1) makes the start itself single-winner, so two concurrent "start processing" requests cannot both run.

## Phase 2 — extraction into staging and comparison (implemented)

- `POST api/requirement-sources/{versionId}/process-version` (BA/Admin) claims the version, extracts it, compares it and saves the result; `GET .../comparison` reads it (no AI call). Migration `20261202120124_AddSrsVersionStaging` adds `SrsStagedRequirements`, `SrsRequirementChanges` and `RequirementSources.ProcessingSummaryJson` (additive only).
- **Extraction** is the normal extraction (`RequirementGenerationService.ExtractForStagingAsync`): the same prompt, AI call, merge, verbatim-word resolution, evidence checks and payloads (`PrepareExtractionAsync`, `FunctionalPayload` / `NonFunctionalPayload` / `AcceptancePayload`, shared with `PersistAsync`), but returning staged items instead of saving artifacts. The whole document is extracted; each item once per document (by ID, else by its words). Items only the model infers and AI suggestions are never staged.
- **Comparison** (`SrsRequirementComparer`, pure): source ID first (Unchanged / Unchanged-reworded / Modified, or Uncertain when the existing requirement has no recorded source words); then wording within the same kind (Unchanged — with `IdChanged` for a renumbering, to be confirmed —, Uncertain with candidates, or New); then Removed for SRS-stated requirements of earlier versions of the same document that nothing matched or claimed. Rejected requirements, accepted suggestions and other documents are never "removed". An Uncertain item's candidates are not also reported as Removed. Thresholds: reworded ≥ 0.85, same wording ≥ 0.92, similar ≥ 0.50 (Dice over content words); material differences = numbers, obligation (shall/must vs should/may), negation, 3+ content words changed, or 2+ words only added / only removed.
- **Baseline** = every FR, NFR and requirement-level AC of the project (any source, any status). Changes never reference artifacts by foreign key (id + code copied).
- **Missing IDs**: IDs the document defines (SourceRequirementInventory) that were not staged are listed in the comparison, never dropped silently.
- **Current version**: superseded by phase 3 (see "Latest compared vs active baseline" below).

Verified on SQL Server (disposable test database): `SrsVersionSqlTests.Processing_start_and_withdrawal_cannot_both_succeed` races two EF contexts in both orders — the second save fails with a concurrency exception and the first state stands; a withdrawal of a version processing has claimed is refused with 409 through the API.

## Phase 3 — BA review of a compared version (implemented)

**Endpoint.** `POST api/requirement-sources/{versionId}/changes/{changeId}/decision` with `{ decision, comment, requestId, resolution?, candidateArtifactId? }` (`SrsChangeReviewService`). The comparison (`GET .../comparison`) now carries, per change, `decisionRequired`, `allowedDecisions`, `outcome`, the result artifact and every decision, plus a review summary. Migration `20261202125129_AddSrsChangeReview` adds `SrsChangeDecisions` and six nullable columns on `SrsRequirementChanges` (additive only).

**What needs a decision.** New, Modified, Removed and Uncertain always; Unchanged only when flagged for confirmation (an ID change). Other Unchanged items are `NotRequired` (a rewording is shown, not asked).

**Review status (a concurrency token).**

| From | BA (Business Analyst / Administrator) | Reviewer step (Reviewer / BA / Administrator) | System |
|---|---|---|---|
| Pending | Accept → Accepted (Removed: → RetirementProposed), Reject → Rejected, RequestModification → ModificationRequested | | Superseded |
| ModificationRequested | Accept, Reject | | Superseded |
| RetirementProposed | | ApproveRetirement → Accepted (artifact Retired), RejectRetirement → Rejected | Superseded |

A comment is required to reject, to request a modification and to reject a retirement.

**Effects of Accept** — always through the existing workflow, never an approval:

- **New** (or an Uncertain item taken as new): a `Draft` requirement, `CreatedByUserId` = the deciding BA (so the existing author rule stops them approving it), `RequirementSourceId` = the document (version 1, where the workspace lists it), payload = the staged payload (its passage and evidence point at the version that states it) plus `SrsVersionChange` provenance (server-owned, kept on edit). Refused (409) if an active requirement of that kind already has the ID (or, without an ID, the same words).
- **Modified** (or an Uncertain item matched to the candidate the BA names): option A — a new version of that requirement with the version's statement; an approved one goes to `UnderReview` while `ApprovedVersion` keeps the approved content; impact notices flag downstream work (never changed). The BA who accepted it cannot approve that revision (`SrsChangeReviewRules.ProposedCurrentVersionAsync`, checked in `ArtifactService.UpdateStatusAsync`); the existing author rule and evidence / NFR-target gates still apply. **A reviewer's rejection of such a revision restores the approved content** as a new version with status Approved (the rejected revision stays in history; its open impact notices are acknowledged): a rejected proposal never demotes an approved requirement.
- **Unchanged with an ID change**: the new ID (and passage) recorded as a version; content, status and approval unchanged (provenance, like an NFR target confirmation).
- **Removed**: a retirement proposal only. A reviewer who is neither the proposer nor the requirement's author approves it: the artifact becomes `Retired` in a new version (approval history kept), a `CommentOnly` review is recorded, downstream is flagged by impact notices, links stay.

**Uncertain** items are never merged by themselves: Accept requires `MatchCandidate` with one of the item's candidates, or `AddAsNew`.

**Safety.** Every decision is a `SrsChangeDecision` row (reviewer, acting role, time, comment, version number, change, from/to status, result artifact and version) saved in the same save as its effect and the change's new status. `ReviewStatus` and the artifact tokens make concurrent decisions single-winner (409, nothing saved). A decision is refused when the affected requirement changed since the comparison (`ExistingArtifactVersion`, or the candidate's version), or since a retirement was proposed. `RequestId` is unique (`IX_SrsChangeDecisions_RequestId`): a repeated request, including one sent twice at the same moment, is answered with the decision it made (`replayed: true`), never decided twice. Nothing downstream is generated.

**Superseded.** ~~Comparing a later version closes the earlier versions' open changes as `Superseded`.~~ Replaced in phase 4 (decision 3): a later version is not compared while an earlier one has unresolved decisions, and open items are never closed automatically. The `Superseded` status and `Supersede` decision kind stay in the enums (stored ints) but nothing writes them any more.

**Latest compared vs active baseline.** A version's review is complete when every change that needs a decision was decided, nothing accepted still waits for a reviewer (a draft or revision not yet approved, a retirement not yet decided) and nothing was superseded. Only then is it the active baseline; until then version 1 (or the previous complete version) stays the baseline. Version history and comparisons are never deleted.

**Retired status (`ArtifactStatus.Retired = 7`).** Appended to the int enum (no schema change; existing values unchanged). `ArtifactStatusTransitions.InactiveStatuses` = Rejected + Retired; no human transition reaches or leaves Retired. Audited sites:

| Area | Behaviour for Retired |
|---|---|
| Generation inputs (`GenerationInputs`), gap analysis, user-story AC context, extraction status counts | excluded, as Rejected |
| Lifecycle evidence (approval and baseline checks, conflict pairs) | excluded from the live set: neither pending nor approved |
| Traceability matrix | row kept with its links, `retired: true` (UI marks it); gaps: work traced only to it is reported, as for Rejected |
| Linking (`LinkToRequirementAsync`) | refused to or from a retired artifact |
| Work records / Implemented-Verified promotion | excluded (not approved-or-later; retired tasks/tests don't count) |
| Edit, status change, NFR target confirmation | refused (409) |
| Comparison | never matched or reported Removed; an ID it had, stated again, is New ("FR-xxx had this ID but is retired") |
| Extraction de-duplication (`takenIds`) and "already extracted, never suggest" lists | **kept on purpose**: a retired requirement's ID is never re-extracted from version 1 or re-suggested |
| Source ID coverage of version 1 | **kept on purpose**: the ID was extracted (coverage of V1 is extraction completeness, not an active scope) |
| Visibility (approved-only roles) | not visible (not approved-or-later) |
| Dashboard | in totals, not in approved / pending / rejected counts; planned tasks exclude it |
| Frontend | label "Retired", own chart bucket, no edit / decision / generation controls, bulk generators skip and report it, matrix link candidates exclude it |

**Known limits.** While a revision is under review the requirement counts as needing approval in stage gates and is hidden from approved-only roles (the existing edit-after-approval behaviour); its approved content stays identified by `ApprovedVersion`. A restored requirement returns to Approved (not Implemented / Verified, which the system re-derives from work records).

## Phase 4 — impact analysis and incremental generation (implemented)

No migration: phase 4 reads the phase 1–3 tables and the existing traceability relationships, and writes artifacts only through the existing generators.

**Decisions applied.** (1) Re-review gates unchanged: a proposed revision of an approved requirement stays Under Review until a reviewer approves it; `ApprovedVersion` keeps the approved content. (2) A reworded but unchanged requirement needs no decision; its approved wording, version and history are untouched (`Unchanged`, `NotRequired`). (3) A new version may be uploaded during a review, but is not compared while an earlier version has unresolved decisions (below). (4) Impact analysis and (5) incremental generation as below.

**A new version during an unresolved review (`SrsComparisonGate`).** `process-version` is refused before the processing claim — nothing extracted, no AI call, nothing saved — when an earlier compared version of the document has a change whose outcome still waits: open or modification requested (for a Business Analyst), or accepted with its draft / revision / retirement not yet decided (for a Reviewer). 409 `srs_comparison_blocked` carries `blockers` (`versionNumber`, `label`, `waitingFor`, `outcome`, `resultCode`, `action`). The versions response carries the same list as `comparisonBlockers` for the version waiting to be compared, and the UI shows it on that version with the Compare button disabled. A version older than an already compared one is refused as out of date. Upload itself is unchanged (still one pending version per document).

**Impact (`GET requirement-sources/{v}/impact`, `SrsVersionImpactService`).** Read-only; no artifact, link, notice or decision is written. The walk is the existing §22 downstream walk, moved unchanged into `ImpactGraph` and exposed as `IImpactAnalysisService.TraceDownstreamAsync` (one graph load for all roots, 6 hops here; the notices keep 3). Each change is put in one category — `new` (traced from the accepted draft, usually nothing yet), `modified`, `removed` (retirement not yet approved), `retired`, `unchanged`, `uncertain` (not matched yet: no impact until the BA matches it or adds it as new) — and each reached artifact is reported with direct (1 hop) / indirect, hop count, path, reason ("AC-001 derived from US-001, which traces to FR-002 (modified in version 2) - 2 links away."), status and whether an open impact notice already flags it. Totals count each artifact once and leave out changes rejected by the BA or the reviewer (listed as "no effect"). Downstream of unchanged requirements is counted as unaffected, never listed as affected. Visibility: callers who may read sources; reported artifacts filtered by `CanSee`.

**Incremental generation (`GET …/incremental-generation`, `POST …/incremental-generation/steps`, `SrsIncrementalGenerationService`).**

| Rule | How |
|---|---|
| Only genuinely new or approved modified requirements | eligible = an Accepted change (New, Modified, or Uncertain matched / added as new) whose result artifact is approved-or-later with `ApprovedVersion == CurrentVersion`. Everything else is listed with its reason: waiting for BA, waiting for reviewer, rejected by BA or reviewer, edited since approval, retired, SRS-stated AC. Removed and unchanged are never generated for. |
| Only missing or demonstrably affected | FR without a story → stories (new targeted method `IUserStoryService.GenerateStoriesForRequirementAsync`: one FR in the prompt, every story linked to it); stories without criteria → criteria (existing `onlyIfMissing`); FR/NFR without a test → tests; a modified FR/NFR whose tests all predate the accepted revision → tests for the revision (old tests stay, flagged). Existing downstream of a modified requirement is listed as "left unchanged"; design, API, data entities, rules and tasks are not generated incrementally (whole-document stage generators). |
| Preview + explicit confirmation | the plan is read-only (no AI). A step runs only with `confirmed: true` and the step's token (over the requirement's current and approved version); a changed requirement → 409. The UI shows a confirmation dialog with scope and AI-call estimate. |
| No duplicates on retry / repeat | every request re-plans from the current state: a completed step answers `alreadyDone` with no AI call; a partial failure keeps what was saved and the retry does only what is still missing; generators keep their fingerprint de-duplication and "only if missing" checks; a step already running is refused (in-process lock, one API instance). |
| Draft / review state, approval separation | generated artifacts are `AiGenerated`, created by the requesting BA, approved only through the normal workflow; no review or approval row is written. BA / Administrator run steps; reviewers see the preview. |

**Known limits.** ~~The duplicate guard is in-process.~~ Replaced in phase 5 by database-backed claims (below). Tests for a revision are judged "missing" by creation time against the accept decision. Accuracy on the real extended SRS is unverified (not supplied): all phase 4 tests use synthetic fixtures.

## Phase 5 — database-backed idempotency and end-to-end verification (implemented)

**The race fixed.** Phase 3 checked for an earlier decision with the same `RequestId`, then decided. Of identical requests sent at once, a loser could pass that check before the winner committed and then fail on a later guard (e.g. "FR-003 already states GUI-RO-01"), answering 409 although the original request succeeded. Seen once in the phase 4 full run.

**Mechanism (`IdempotencyStore`, table `IdempotencyRecords`, migration `20261203072634_AddIdempotencyRecords`).** One row per `(Scope, Key)`, unique index `IX_IdempotencyRecords_Scope_Key`; `RequestHash` (what was asked, by whom); `Status` InProgress / Completed / Failed; `Attempt` (concurrency token); `ResultJson`; `ErrorKind` / `ErrorMessage`; `LeaseExpiresAt`; FK to the project (cascade).

| Step | Guarantee |
|---|---|
| Claim | the request INSERTs its row before any work; the unique index lets exactly one of N identical requests win, whichever process or API instance it runs in |
| Losers | read the winner's row; while it is InProgress they poll the database (decisions: up to 30 s; generation steps: 5 s, then 409 "already running") and return the winner's outcome |
| Completion | a decision's row is marked Completed **in the same save** as the decision, its artifact effect and the change status (atomic); a generation step's row after the generators saved |
| Failure | the row records the refusal (kind + message); waiting duplicates receive the same refusal; a later retry re-claims it (Attempt token: one winner) |
| Crash | an InProgress row whose lease expired (decisions 2 min, steps 15 min) is taken over by the next request |
| Reuse | the same key with a different request (hash) is refused, never answered with another request's result |

**Decisions** (`srs-change-decision`, key = `RequestId`): identical requests all receive the original decision (`replayed` for all but one); a retry after success is answered, never 409. The phase 3 unique `RequestId` index on `SrsChangeDecisions` stays as a backstop.

**Incremental generation.** `srs-incremental-step-request` (key = the client's `requestId`, or step key + token for older clients): a repeat of a completed request returns its **original** result (`replayed: true`, the codes it created), no AI call. `srs-incremental-step-lock` (key = version + step, a mutex released on completion or failure): a second run of the same step — another user, another instance — is refused while one runs; the in-process lock is gone. A failed step keeps what was saved; the retry re-plans and generates only what is still missing.

**Verified on SQL Server (disposable database), repeatable:** 3 rounds × 8 identical simultaneous decisions; 8 identical decisions split across **two API instances** sharing one database (then retries on both: replayed, not 409; a different decision under the same id: 409, nothing saved); identical requests whose original is refused all receive that refusal; an abandoned claim taken over after its lease; the database refusing a second claim; one generation step requested on two instances at once (one AI call, one story set) and its repeat on the other instance (original result, no AI call); a failed criteria step retried with the same request (only the missing story generated for), then repeated (original result). Concurrency tests run 5× consecutively: all green.

**End to end (`End_to_end_upload_compare_decide_approve_baseline_impact_generate_trace_and_lifecycle`, through the API):** upload V1 → extract → reviewer approves → downstream seeded → upload V2 → compare (unchanged / modified / removed / 2 new) → impact (direct + indirect) → no generation before review → BA accepts the modification, a new requirement and the removal, rejects the other new one → still no generation, baseline still V1 → reviewer approvals: the baseline moves to V2 only with the last approval (the retirement) → generation plan: only the approved new FR and the approved revision (the rejected and unchanged ones excluded) → steps run → all AI Generated, none approved → repeats replayed, no AI call, no duplicate → every pre-existing artifact (except the revision and the retirement), link, version row and review unchanged; the approved v1 of the revised requirement kept → traceability matrix: new FR with story and tests, revised FR with old and new tests, retired FR marked retired with its links → lifecycle checks evaluate.
