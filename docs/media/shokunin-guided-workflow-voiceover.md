# Shokunin Studio — Guided Define → Publish → Run Demo & Voice-Over Scripts

Every clip below is encoded as **1440×860 H.264 `.mp4`** (`yuv420p`, `faststart`) and paced to match Google Vids' AI narrator (~130 WPM) with ~1–2s of breathing room per scene so the visuals and narration stay locked in sync.

- **Combined full clip**: [`shokunin-guided-demo-full.mp4`](shokunin-guided-demo-full.mp4) (`121.6s`, `2.9 MB`)
- **Scene-by-scene clips** (recommended for Google Vids): [`vids-scenes/`](vids-scenes/)

## Quick Setup in Google Vids (5 Scenes — Zero Drift)

1. Create a new blank project in **Google Vids** with **5 scenes**.
2. On each scene, upload its matching `vids-scenes/scene-N-*.mp4` clip and resize it to fill the canvas.
3. Open **Voiceover → Current scene**, paste only that scene's script below, choose your voice (e.g. *Explainer* or *Narrator*), and click **Insert voiceover**.
4. *(Optional)* Add a subtle crossfade between scenes and export as MP4.

---

## Scene 1 — What is Shokunin & Starting a Draft (`22.8s`)

**Clip**: [`vids-scenes/scene-1-intro-and-new-draft.mp4`](vids-scenes/scene-1-intro-and-new-draft.mp4) (`572 KB`)

*(On screen: Workflow Studio opens in Guided Mode with the live flow preview beside it; clicking **New** creates an unpublished local draft and opens the blueprint picker.)*

**Paste into Vids Voiceover (47 words · ~21.7s):**
> Meet Shokunin — a durable, schema-driven workflow and statechart orchestration engine built to power real business processes, with an embeddable, themeable Studio UI that drops straight into host apps like Dojo. With Guided Mode as the default, business users never have to touch raw JSON or hand-wire flow diagrams.

---

## Scene 2 — Guided Workflow Authoring (`25.5s`)

**Clip**: [`vids-scenes/scene-2-define-workflow.mp4`](vids-scenes/scene-2-define-workflow.mp4) (`608 KB`)

*(On screen: Selecting the **Webhook & Notification** blueprint, naming it "Customer Onboarding Webhook", adding an **Audit Checkpoint** step from Discovery, picking retry handling in Step 3, and reviewing the plain-English summary in Step 4.)*

**Paste into Vids Voiceover (52 words · ~24.0s):**
> Inside our unpublished local draft, we give the workflow a plain-English name and step through the guided wizard. In Step 2, we add an Audit Checkpoint from the server's Discovery catalog — watching the live flow preview update automatically. In Step 3, we pick plain-English retry handling, and Step 4 summarizes everything with real-time validation.

---

## Scene 3 — Visual Canvas Peek, Approve & Publish, and Run (`22.3s`)

**Clip**: [`vids-scenes/scene-3-publish-and-run.mp4`](vids-scenes/scene-3-publish-and-run.mp4) (`518 KB`)

*(On screen: Switching briefly to the **Visual Canvas**, clicking **Approve & Publish** to mint v1 in the catalog, and clicking **Run** to launch an execution on `/runs`.)*

**Paste into Vids Voiceover (44 words · ~20.3s):**
> Power users can jump into the Visual Canvas or Raw Monaco editor anytime without losing a thing. Once we're happy, we click Approve and Publish to mint version 1 in the immutable catalog — and click Run to launch a live workflow execution.

---

## Scene 4 — Statechart Lifecycle & Live Dry-Run (`27.4s`)

**Clip**: [`vids-scenes/scene-4-statechart-dryrun-publish.mp4`](vids-scenes/scene-4-statechart-dryrun-publish.mp4) (`784 KB`)

*(On screen: Switching to Statechart Studio, starting an **Expense Approval** draft, stepping through Data Fields, Stages & 48h SLA Timers, and Rules & Routing, testing `amount = 1500` in the live **Dry-Run** simulator, and publishing v1.)*

**Paste into Vids Voiceover (55 words · ~25.4s):**
> The same guided experience powers Entity Lifecycles in Statechart Studio. Starting from an Expense Approval blueprint, we define business data fields, stages, 48-hour SLA escalations, and plain-English routing rules. Before publishing, we test it in the live Dry-Run simulator: entering fifteen hundred dollars routes straight to Director Review on the diagram. Then we Approve and Publish.

---

## Scene 5 — Schema-Driven Entity Creation & Live Action (`21.8s`)

**Clip**: [`vids-scenes/scene-5-entity-create-and-action.mp4`](vids-scenes/scene-5-entity-create-and-action.mp4) (`632 KB`)

*(On screen: Switching to Entities, selecting `expense-approval (v1)` to auto-generate typed inputs from `dataSchema`, creating the entity, and clicking `expense.submitted` → **Send Action** to advance it live.)*

**Paste into Vids Voiceover (43 words · ~19.8s):**
> Finally, on the Entities screen, picking our newly published Expense Approval lifecycle automatically generates a clean form from its data schema — no JSON required. We create the expense and click expense submitted to advance it live, with a complete transition audit log.

---

## Optional Opening Title Card Narrative

> Shokunin is a durable orchestration platform for long-running business lifecycles and automated workflows. It combines an immutable, versioned definition catalog, statechart execution with SLAs and human-in-the-loop approvals, and an embeddable Angular Studio UI that inherits your host application's branding.
