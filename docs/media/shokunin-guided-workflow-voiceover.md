# Shokunin Studio — Guided Define → Publish → Run Demo & Voice-Over Script

**Video file**: [`shokunin-guided-workflow-demo.webm`](shokunin-guided-workflow-demo.webm) (`1440×860`, ~50 seconds)

---

## Voice-Over Narrative Script (Time-Coded)

*Paced for a natural ~140–150 WPM read. Each timestamp lines up with the on-screen action in `shokunin-guided-workflow-demo.webm`.*

### Intro — What is Shokunin? (`0:00 – 0:06`)
*(On screen: Workflow Studio opens in Guided mode with the live flow diagram beside it; clicking **New** starts an unpublished draft.)*

> **"Meet Shokunin — a durable, schema-driven workflow and statechart orchestration engine built to power real business processes, with an embeddable, themeable Studio UI that drops straight into host apps like Dojo.**
> **With Guided Mode as the default, business users don't have to touch raw JSON or hand-wire flow diagrams."**

---

### Act 1 — Define a Workflow Draft (`0:06 – 0:17`)
*(On screen: Picking the **Webhook & Notification** blueprint, naming it "Customer Onboarding Webhook", adding an **Audit Checkpoint** step, reviewing plain-English retry policies, and checking the plain-English summary.)*

> **"To create a new automation, we click New to open an unpublished local draft — saved safely in the browser until we're ready. We can start from a host-provided blueprint like *Webhook & Notification*, give it a plain-English name, and step through a short wizard.**
> **In Step 2, we add an *Audit Checkpoint* from the server's Discovery catalog — watching the live flow preview update automatically.**
> **In Step 3, we pick plain-English failure handling — like retrying three times before pausing — and Step 4 gives us a readable summary with real-time engine validation."**

---

### Act 2 — Tweak, Approve & Publish → Run (`0:17 – 0:24`)
*(On screen: Switching briefly to the **Visual Canvas**, clicking **Approve & Publish**, then clicking **Run** to jump straight into `/runs`.)*

> **"Power users can still jump into the Visual Canvas or Raw Monaco editor anytime without losing a thing. Once we're happy, we click *Approve & Publish* to mint version 1 in the immutable catalog — and click *Run* to launch a live execution right on the Runs screen."**

---

### Act 3 — Define, Dry-Run & Publish a Statechart Lifecycle (`0:24 – 0:39`)
*(On screen: Switching to Statechart Studio, creating an **Expense Approval** draft, stepping through Data Fields, Stages & 48h SLA Timers, Rules & Routing, testing `amount = 1500` in the **Dry-Run** simulator, and publishing v1.)*

> **"The exact same guided experience powers Entity Lifecycles in Statechart Studio. Starting from an *Expense Approval* blueprint, we define the business data fields, stages, 48-hour SLA escalations, and plain-English routing rules — compiled to JMESPath behind the scenes.**
> **Before publishing, we test it right inside the live Dry-Run simulator: entering $1,500 and firing *expense.submitted* routes straight to *director_review* on the diagram. Everything checks out, so we *Approve & Publish*."**

---

### Act 4 — Create & Advance a Live Entity (`0:39 – 0:50`)
*(On screen: Switching to Entities, clicking **Create Entity**, selecting `expense-approval (v1)` to auto-render typed inputs from `dataSchema`, filling title & amount, creating the entity, and clicking `expense.submitted` → **Send Action**.)*

> **"Finally, on the Entities screen, selecting our newly published *Expense Approval* lifecycle automatically generates a clean form from its data schema — no JSON required. We enter the expense details, create the entity, and click *expense.submitted* to advance it live — with a complete, auditable transition log from start to finish."**

---

## Standalone Brief Intro (Optional Opening Title Card)

> **"Shokunin is a durable orchestration platform for long-running business lifecycles and automated workflows. It combines an immutable, versioned definition catalog, statechart execution with SLAs and human-in-the-loop approvals, and an embeddable Angular Studio UI that inherits your host application's branding. Here's how a business user can go from an idea to a live, running process in under a minute — without writing a line of JSON."**
