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

### 1. Multi-model review — minimum two models

Run the change through an adversarial **Mixture-of-Agents (MoA)** review using **at least two
independent models** before opening the PR. "Independent" means different models / different lanes — not
the same model asked twice.

- Each reviewer looks for correctness, edge cases, and regressions; a rubber-stamp "looks good" is not a
  review.
- Record what each model flagged and how you resolved each finding.
- One model agreeing with itself does not count as a second opinion.

### 2. Tests

- The existing test suite must pass.
- New or changed behavior needs a test. If you touched the evaluator, scrubber, purge, kill list, or
  settings resource, add or update tests that cover the change.
- State which tests you ran and their result.

### 3. Evidence-based submission

Show your work in the PR:

- The commands you ran and their output — test results, build, lint/typecheck.
- The MoA review artifacts from requirement 1: what the models found, and what you changed in response.
- A clear description of what changed and why.

## What gets rejected

- **Unreviewed generated code.** Changes produced without a multi-model review pass. The review is the
  submitter's job, not the maintainer's.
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
