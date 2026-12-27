# Contributing to this fork

This fork accepts **AI-assisted contributions**, which upstream Whisparr does not. That freedom comes
with a bar, because generated code is cheap to produce and expensive to trust after the fact. Every
submission is expected to arrive **reviewed, tested, and evidenced** — before it is opened, not after.

The short version: **we merge evidence, not assertions.** A change that has not survived an independent
review and a green test suite is a claim, not a contribution, and will be closed without a detailed
read. We do not spend maintainer review effort correcting work that a proper review pass should have
caught beforehand.

## Requirements for a submission

A pull request must meet all three. Missing any one is grounds for closure.

### 1. Multi-model review — minimum two models, with proof

Run the change through an adversarial **Mixture-of-Agents (MoA)** review using **at least two
independent models** before opening the PR, and **submit the review artifacts with the PR**. A claim
that a review happened, without the artifacts, is treated as no review.

**Who reviews — the higher tier audits the worker.** The reviewing model(s) must be *higher-capability*
than the model that produced the change. A model never reviews its own work, and a same-tier peer pass
doesn't count: the reviewer has to be strong enough to catch what the worker missed. A frontier model
auditing a small or cheap worker's output is the point — the worker that wrote the code does not get to
grade itself, and a peer of equal rank is not an independent check.

**What the proof must contain** (it ships with the PR):

- **Model identities** — which model generated the work and which models reviewed it, enough to verify
  the reviewer is a higher tier than the worker and that the reviewers are distinct from each other.
- **The findings** — what each reviewer flagged, severity-ranked.
- **Disposition of every finding** — fixed, waived-with-reason, or rejected. Unresolved findings block
  the PR.
- **The raw review output** — the actual per-model reports/logs, not a paraphrased summary, so the review
  can be re-checked rather than taken on faith.

**How much artifact — tiered by risk:**

- **Light changes** (docs, comments, config, anything with no runtime behavior change): a structured
  **review report** is enough — model identities, findings, dispositions.
- **Substantive changes** (any code or behavior change — logic, schema, API, migrations, or anything in
  the evaluator / scrubber / purge / kill list): **full raw review artifacts** from each reviewer, plus
  the findings and dispositions.
- **Destructive or security-sensitive changes** (purge/scrub delete paths, migrations, auth): the full bar
  *plus* explicit maintainer sign-off before merge.

### 2. Tests

- The existing test suite must pass.
- New or changed behavior needs a test. If you touched the evaluator, scrubber, purge, kill list, or
  settings resource, add or update tests that cover the change.
- State which tests you ran and their result.

### 3. Evidence-based submission

Show your work in the PR:

- The commands you ran and their output — test results, build, lint/typecheck.
- The MoA review artifacts from requirement 1 — model identities, findings, dispositions, and the raw
  review output at the tier your change requires. A PR without them is incomplete.
- A clear description of what changed and why.

## What gets rejected

- **Unreviewed generated code.** Changes produced without a multi-model review pass. The review is the
  submitter's job, not the maintainer's.
- **Review without proof.** A MoA review that is claimed but not evidenced with artifacts, or one where
  the reviewer was not a higher tier than the worker.
- **Untested changes.** No test and no reproducible run behind the claim.
- **Vague submissions.** No description of what changed, why, or how it was verified.

## Why this bar exists

AI makes plausible-looking changes trivial to generate and no easier to trust. The cost of a wrong merge
lands on everyone running the fork, so verification has to happen *before* the PR. Two independent model
reviews plus a green test suite is the cheapest path to trustworthiness — and it belongs to the person
submitting the change.

## Upstream contributions

Changes intended for upstream Whisparr follow upstream's process (see the wiki). Upstream does not accept
AI-assisted contributions; this fork exists so that work can live here instead.

---

*The Scene Filter and Library Purge utility in this fork were built with this same process: multi-model
MoA review, adversarial rounds, and evidence-based verification against the live source. See
`docs/scene-filter.md` for the feature reference.*
